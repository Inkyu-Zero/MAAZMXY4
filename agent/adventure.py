# -*- coding: utf-8 -*-
#
# 造梦西游4 · 生存大冒险 自动答题
# 作者：InkyuZero   (https://github.com/Inkyu-Zero/MAAZMXY4)
#
# 本项目基于 MaaFramework 开发，完全免费。
# 如果你是付费获得的，请及时申请退款 —— 本项目从未收费。
#
"""生存大冒险 —— Agent 侧实现。

分工：
  pipeline 负责「截图 / 判断是否还在答题界面 / 点击识别框」；
  本文件负责「OCR 题干 → 匹配事件 → 读当前属性 → 查表决策 → 返回要点的那一行」。

调用方式（pipeline）：
  "生存大冒险_读题": recognition = Custom(adventure_read), action = Click, target = true(自身)
  → 本识别器返回的 box 就是目标选项行的矩形，pipeline 的 Click 点其中心。

事件识别依据在 agent/data/adventure_ui.json 的 events.*.match（正则列表）。
未登记的事件仅记录到 debug/adventure/collected.jsonl，等待新的可识别画面。
"""

from __future__ import annotations

from functools import lru_cache
import json
import os
import re
import sys
import threading
import time
from typing import Any, Dict, List, Optional

_HERE = os.path.dirname(os.path.abspath(__file__))
_ROOT = os.path.dirname(_HERE)

# pipeline 里的 roi / target 全是按 1147x720 写的。窗口尺寸一变（1410x885 等），
# 死坐标就整体偏掉。这里在任务进场时按实际帧尺寸把所有 roi / target 重算一遍，
# 提交给 MAA —— 这样就不用再去改 controller 的截图尺寸了。
#
# 为什么不能靠 set_screenshot_target_short_side 把截图压成 1147x720：
# MFA 停任务时会自己再发两条 MaaControllerSetOption 恢复 controller 配置，
# 和截图后处理线程抢着写 image_target_*，12-01 00:14:26 那次闪退就是这么来的。
_BASE_W = 1147.0
_BASE_H = 720.0
_RESCALED: set = set()


def _scale_box(box, kx, ky):
    return [int(round(box[0] * kx)), int(round(box[1] * ky)),
            max(1, int(round(box[2] * kx))), max(1, int(round(box[3] * ky)))]


def _scale_point(pt, kx, ky):
    return [int(round(pt[0] * kx)), int(round(pt[1] * ky))]


def _scale_template(raw_name, kx, ky):
    """把模板图按 kx/ky 缩一份存到 image/_scaled/，返回相对路径。

    MAA 的 template 路径相对 resource/base/image/，所以这里也用相对路径。
    缩过的文件按「原名 + 尺寸」命名，同一尺寸只会生成一次。
    """
    src = os.path.join(_ROOT, "resource", "base", "image", raw_name)
    if not os.path.isfile(src):
        return ""
    tag = "%dx%d" % (int(round(kx * 100)), int(round(ky * 100)))
    stem, ext = os.path.splitext(raw_name)
    out_name = "%s_%s%s" % (stem, tag, ext or ".png")
    out = os.path.join(_ROOT, "resource", "base", "image", out_name)
    if os.path.isfile(out):
        return out_name
    try:
        import cv2 as _cv2  # noqa: PLC0415
        import numpy as _np  # noqa: PLC0415
        img = _cv2.imdecode(_np.fromfile(src, dtype=_np.uint8), _cv2.IMREAD_UNCHANGED)
        if img is None:
            return ""
        h, w = img.shape[:2]
        tw, th = max(1, int(round(w * kx))), max(1, int(round(h * ky)))
        small = _cv2.resize(img, (tw, th), interpolation=_cv2.INTER_AREA)
        os.makedirs(os.path.dirname(out), exist_ok=True)
        ok, buf = _cv2.imencode(ext or ".png", small)
        if not ok:
            return ""
        buf.tofile(out)
        return out_name
    except Exception as error:                           # noqa: BLE001
        _log("缩模板失败 %s：%s" % (raw_name, error))
        return ""


def rescale_pipeline(context, pipeline_name, frame) -> int:
    """按实际帧尺寸把 pipeline 里所有 roi / target 重算一遍，返回改了几个节点。

    只改带坐标的字段，其它一律不碰；同一 (controller, 文件, 尺寸) 只算一次。
    """
    if frame is None or getattr(frame, "shape", None) is None:
        return 0
    try:
        height, width = int(frame.shape[0]), int(frame.shape[1])
    except Exception:                                    # noqa: BLE001
        return 0
    if width <= 0 or height <= 0:
        return 0
    controller = getattr(getattr(context, "tasker", None), "controller", None)
    key = (id(controller), pipeline_name, width, height)
    if key in _RESCALED:
        return 0
    kx, ky = width / _BASE_W, height / _BASE_H
    if abs(kx - 1.0) < 0.005 and abs(ky - 1.0) < 0.005:
        _RESCALED.add(key)
        _log("坐标重算：%s 已经是 %.0fx%.0f，不用改" % (pipeline_name, width, height))
        return 0

    path = os.path.join(_ROOT, "resource", "base", "pipeline", pipeline_name)
    try:
        with open(path, "r", encoding="utf-8") as fp:
            data = json.load(fp)
    except Exception as error:                           # noqa: BLE001
        _log("坐标重算：读 %s 失败 %s" % (pipeline_name, error))
        return 0

    overrides = {}
    for node, body in data.items():
        if node.startswith("$") or not isinstance(body, dict):
            continue
        patch = {}
        param = body.get("recognition", {})
        param = param.get("param", {}) if isinstance(param, dict) else {}
        roi = param.get("roi") if isinstance(param, dict) else None
        if isinstance(roi, list) and len(roi) == 4:
            patch.setdefault("recognition", {}).setdefault("param", {})["roi"] = _scale_box(roi, kx, ky)
            patch["recognition"]["type"] = body["recognition"].get("type")

        act = body.get("action", {})
        act_param = act.get("param", {}) if isinstance(act, dict) else {}
        if isinstance(act_param, dict):
            changed = False
            for field, fn in (("target", _scale_box), ("begin", _scale_point),
                              ("end", _scale_point)):
                val = act_param.get(field)
                if isinstance(val, list) and len(val) in (2, 4):
                    patch.setdefault("action", {}).setdefault("param", {})[field] = fn(val, kx, ky)                         if len(val) == 4 else fn(val, kx, ky)
                    changed = True
            if changed:
                patch["action"]["type"] = act.get("type")
        if patch:
            overrides[node] = patch

    if not overrides:
        _RESCALED.add(key)
        return 0
    # 光缩 roi 不够：模板图本身也是按 1147 裁的，放到 1410 画面上会小一圈。
    # 2026-12-07 实测：1410 帧 + 未缩放模板(xunbao 34x42) = 0.6097，
    # 同一个模板按 1.229 放大到 42x52 之后 = 0.9845，差得很干净。
    # 但 richanghuodong/ 下有一批是用户直接从游戏窗口（1410）截的，
    # 那批尺寸就是实际尺寸，再缩反而对不上 —— 所以只对按 1147 裁的那几张缩放。
    _SCALE_TEMPLATE_NODES = {
        "迷宫寻宝_识别菜单", "迷宫寻宝_点图标",
    }
    for node, patch in list(overrides.items()):
        param = patch.get("recognition", {}).get("param", {})
        if patch.get("recognition", {}).get("type") != "TemplateMatch":
            continue
        names = data.get(node, {}).get("recognition", {}).get("param", {}).get("template")
        if not isinstance(names, list) or not names:
            continue
        scaled = []
        for raw in names:
            if (node not in _SCALE_TEMPLATE_NODES
                    and str(raw).startswith("richanghuodong/")):
                scaled.append(raw)          # 用户实测尺寸，不动
                continue
            one = _scale_template(raw, kx, ky)
            scaled.append(one if one else raw)
        param["template"] = scaled

    try:
        done = context.override_pipeline(overrides)
    except Exception as error:                           # noqa: BLE001
        _log("坐标重算：提交失败 %s" % error)
        return 0
    if done:
        _RESCALED.add(key)
    _log("坐标重算：%s %.0fx%.0f → 改了 %d 个节点" % (pipeline_name, width, height, len(overrides)))
    return len(overrides)
if _HERE not in sys.path:
    sys.path.insert(0, _HERE)

import adventure_logic as logic  # noqa: E402
from mouse_input import finish_mouse_operation

# 通用本地扩展点：仓库版与自用版内容完全一致，靠「有没有这个模块」决定行为。
# 发布包里没有 adventure_local_hook.py，此处自动为 None，行为与发布版相同。
try:
    import adventure_local_hook as _hook  # type: ignore
except Exception:                             # noqa: BLE001
    _hook = None

from maa.agent.agent_server import AgentServer  # noqa: E402
from maa.context import Context  # noqa: E402
from maa.custom_action import CustomAction  # noqa: E402
from maa.custom_recognition import CustomRecognition  # noqa: E402

# 放在 agent/data 而不是 assets/data：整包 7z 白名单和自动更新包都只带
# resource/、agent/、interface.json 三样，assets/ 不会进包。以前写 assets/data
# 时，用户装完包一跑就 FileNotFoundError（每次识别都抛，按未命中处理 →
# 界面永远认不出来 → 任务卡在「运行中」空转）。
UI_PATH = os.path.join(_ROOT, "agent", "data", "adventure_ui.json")
LOG_DIR = os.path.join(_ROOT, "debug", "adventure")
COLLECTED_PATH = os.path.join(LOG_DIR, "collected.jsonl")
LOG_PATH = os.path.join(LOG_DIR, "adventure.log")

QUESTION_NODE = "生存大冒险_识别题干"
# 改动 agent 代码后改这个值，日志里就能确认「agent 到底加载了哪一版」
AGENT_VERSION = "2026-12-12-dp-ppo"
CHARACTER_NODE = "生存大冒险_角色"
ATTR_NODE_FMT = "生存大冒险_属性_{}"
OPTION_NODE_FMT = "生存大冒险_选项_{}"
# 4 行选项在 1280×720 基准下的 ROI（与 pipeline 里 生存大冒险_选项_N 一致）。
# 只在「整条重读」时用作 pipeline_override 的 roi，正常情况下直接跑节点即可。
_OPTION_ROI = {
    1: [375, 337, 410, 44],
    2: [375, 407, 410, 44],
    3: [375, 476, 410, 44],
    4: [375, 546, 410, 44],
}
BULK_ATTR_NODE = "生存大冒险_属性全部"
CONTINUE_NODE = "生存大冒险_继续冒险"

# 「继续冒险」按钮在 720p 下的位置（由截图实测：原图 1062..1190 x 689..726）
CONTINUE_BOX = [863, 520, 106, 34]


# 选项文本反查事件的置信度门槛（4 行平均相似度）
OPTION_MATCH_THRESHOLD = 0.55

# 截图实测「小玉」的初始六维；interface.json 的输入项取不到值时的兜底
DEFAULT_ATTRS: Dict[str, int] = {
    "健康": 3,
    "战力": 3,
    "智慧": 4,
    "魅力": 5,
    "运气": 3,
    "灵巧": 6,
}


# --------------------------------------------------------------------------- #
# 基础设施
# --------------------------------------------------------------------------- #
class _State:
    """跨题保存的属性账本：OCR 读不到时作为兜底，也便于日志追踪。"""

    attrs: Dict[str, int] = {}
    # 本局答到第几题（0 基）。精确后向归纳要靠它定位「还剩哪些阶段」，
    # 否则第 5 题也会按「10 题全在」来估值。
    question: int = 0
    # 本局各阶段已答过的事件名 {阶段: [事件名, ...]}。
    # 题号优先由「事件属于哪个阶段、在该阶段里排第几个」反推
    # （见 logic.question_for_event），决策次数只作兜底 ——
    # 点击落不到新题上时同一题会被再答一次，用次数会一路把题号推高。
    stage_seen: Dict[int, list] = {}
    # 本局的策略/耗时那行只打一次（重复读取第 1 题时不再刷屏）
    strategy_logged: bool = False
    policy = None  # None 为默认 DP。强化学习仅在本次任务明确选择时加载。
    start_question: int = 0
    answer_detail = None
    # 开局认出的角色名与它的初始六维（第 1 题时识别一次）
    character: str = ""
    char_checked: bool = False
    # 本局初始六维（第 1 题时锁定的那一份）。attrs 会被每题改掉，
    # 上帝模式算最优解必须拿初始值，所以单独留一份。
    initial_attrs: Dict[str, int] = {}
    # 本局建精确归纳表用了多久（用于把「拉表工作量」量化到日志里）
    table_cost: float = 0.0
    # 本局每题得分 {题号(0 基): 分数}。用字典而不是累加一个整数，是为了
    # 「同一题被重复点击」时不会重复计分（实测重复决策很常见，最多一次多 5 次）。
    score_by_q: Dict[int, int] = {}
    # 本局是否已经打过「结算」日志（结算画面每帧都会被读到，只该打一次）
    finished: bool = False
    # 刚刚点过的那一题 (题号, 事件名)：点完选项后答题动画要一两秒，
    # 这期间 pipeline 会再跑一次读题，重复决策会让账本多扣一次属性，
    # 还可能把第二个选项也点进去（实测：螺旋地狱第一次点扣健康的项直接送死）。
    clicked_key: tuple = ()
    repeat_count: int = 0
    # 结算面板的「结束冒险」是否已经点过（防止每轮重复点）
    result_clicked: bool = False
    # 最近一次「有进展」的时刻（识别出题干 / 认出结算面板）。只用于空转提示。
    last_progress_ts: float = 0.0
    idle_warned: bool = False

    def total_score(self) -> int:
        return sum(self.score_by_q.values())


STATE = _State()

# 结算收尾的互斥锁，见 _log_result
_RESULT_LOCK = threading.Lock()


def _ensure_dirs() -> None:
    os.makedirs(LOG_DIR, exist_ok=True)


def _log(msg: str) -> None:
    """写日志文件，同时打到 stdout。

    面板展示交给 pipeline 节点的 `focus`（指向 debug/adventure/panel.md），
    这里只负责落盘 + stdout（进 debug/maafw.log，排查时翻）。
    """
    line = f"[{time.strftime('%H:%M:%S')}] {msg}"
    print(msg, flush=True)
    try:
        from rolling_log import append_log
        append_log(LOG_PATH, line + "\n")
    except Exception:
        pass


if _hook is not None:
    try:
        _hook.configure(_log)
    except Exception:                         # noqa: BLE001
        _hook = None


def _plan_label(decision) -> str:
    """把 Decision.plan 翻成人话，日志里一眼看出走的是哪条策略。"""
    return {
        "seq": "精确·前向规划",
        "stage": "DP·按阶段（后向归纳）",
        "rl": "强化学习（PPO）",
    }.get(getattr(decision, "plan", ""), "启发式")


_LOGGED_ONCE: set = set()


def _log_once(key: str, msg: str) -> None:
    """同一类提示只打一次，避免每题刷屏。"""
    if key in _LOGGED_ONCE:
        return
    _LOGGED_ONCE.add(key)
    _log(msg)


@lru_cache(maxsize=1)
def _ui() -> Dict[str, Any]:
    with open(UI_PATH, "r", encoding="utf-8") as f:
        return json.load(f)


@lru_cache(maxsize=1)
def _events() -> Dict[str, Any]:
    return logic.load_events()


def _to_int(value: Any) -> Optional[int]:
    if isinstance(value, bool):
        return None
    if isinstance(value, int):
        return value
    digits = re.findall(r"-?\d+", str(value or ""))
    return int(digits[0]) if digits else None


def _as_dict(value: Any) -> Dict[str, Any]:
    """custom_action_param / custom_recognition_param 在 binding 里是 JSON 字符串。

    见 source/binding/Python/maa/custom_action.py 的 RunArg.custom_action_param: str。
    """
    if isinstance(value, dict):
        return value
    if isinstance(value, str) and value.strip():
        try:
            parsed = json.loads(value)
            return parsed if isinstance(parsed, dict) else {}
        except json.JSONDecodeError:
            return {}
    return {}


def _pick_text(obj: Any) -> str:
    """兼容不同 binding 版本的文本字段命名。"""
    if obj is None:
        return ""
    if isinstance(obj, str):
        return obj
    if isinstance(obj, dict):
        for key in ("text", "detail", "all", "best"):
            v = obj.get(key)
            if isinstance(v, str) and v:
                return v
        return ""
    for attr in ("text", "detail"):
        v = getattr(obj, attr, None)
        if isinstance(v, str) and v:
            return v
    return ""


def _ocr_detail(context: Context, image: Any, node: str, override: Optional[Dict[str, Any]] = None):
    """和 _ocr 一样跑一次识别，但返回原始 RecognitionDetail（要拿 box 时用）。"""
    try:
        if override:
            return context.run_recognition(node, image, pipeline_override=override)
        return context.run_recognition(node, image)
    except Exception as exc:  # noqa: BLE001
        _log(f"OCR 调用失败（{node}）：{type(exc).__name__}: {exc}")
        return None


def _texts_and_boxes(detail: Any) -> List[tuple]:
    """从 RecognitionDetail 里取出 [(文本, [x, y, w, h]), ...]。

    结算面板要点「结束冒险」按钮，光有文字不够，还得有它的框才能点。
    """
    if detail is None:
        return []
    for group in ("filtered_results", "all_results", "best_result"):
        results = getattr(detail, group, None)
        if results is None and isinstance(detail, dict):
            results = detail.get(group)
        if results is None:
            continue
        if not isinstance(results, (list, tuple)):
            results = [results]
        out = []
        for item in results:
            t = _pick_text(item)
            box = getattr(item, "box", None)
            if box is None and isinstance(item, dict):
                box = item.get("box")
            if t:
                out.append((t, list(box) if box else None))
        if out:
            return out
    t = _pick_text(detail)
    box = getattr(detail, "box", None)
    if box is None and isinstance(detail, dict):
        box = detail.get("box")
    return [(t, list(box) if box else None)] if t else []


def _texts_of(detail: Any) -> List[str]:
    """尽力从 RecognitionDetail 里取出所有 OCR 文本。"""
    if detail is None:
        return []
    texts: List[str] = []
    for group in ("filtered_results", "all_results", "best_result"):
        results = getattr(detail, group, None)
        if results is None and isinstance(detail, dict):
            results = detail.get(group)
        if results is None:
            continue
        if not isinstance(results, (list, tuple)):
            results = [results]
        for item in results:
            t = _pick_text(item)
            if t:
                texts.append(t)
        if texts:
            return texts
    single = _pick_text(detail)
    return [single] if single else []


def _ocr(
    context: Context,
    image: Any,
    node: str,
    all_texts: bool = False,
    override: Optional[Dict[str, Any]] = None,
):
    try:
        if override:
            detail = context.run_recognition(node, image, pipeline_override=override)
        else:
            detail = context.run_recognition(node, image)
    except Exception as exc:  # 兼容不同版本签名/字段失败时不让任务崩掉
        _log(f"OCR 调用失败（{node}）：{type(exc).__name__}: {exc}")
        return [] if all_texts else ""
    texts = _texts_of(detail)
    if all_texts:
        return texts
    return texts[0] if texts else ""


def _ui_attr_order() -> List[str]:
    """界面自上而下的六维顺序（取自 adventure_ui.json 的 attr_rows 键序）。

    注意：与 logic.ATTRS 的顺序不同，按行配对时必须用这个。
    """
    order = list((_ui().get("layout") or {}).get("attr_rows", {}).keys())
    return order if len(order) == 6 else list(logic.ATTRS)


def _read_attrs_each(
    context: Context, image: Any, located: Optional[Dict[str, List[int]]]
) -> Optional[Dict[str, int]]:
    """逐行 OCR 六维：located 非空时用自适应坐标，否则用 pipeline 里的固定 ROI。"""
    attrs: Dict[str, int] = {}
    for name in logic.ATTRS:
        node = ATTR_NODE_FMT.format(name)
        override = None
        if located and name in located:
            override = {
                node: {
                    "recognition": {
                        "type": "OCR",
                        "param": {"roi": located[name], "only_rec": True},
                    }
                }
            }
        for text in _ocr(context, image, node, all_texts=True, override=override):
            value = _to_int(text)
            if value is not None:
                attrs[name] = value
                break
    if len(attrs) != len(logic.ATTRS):
        return None
    return attrs


def _read_attrs_bulk(context: Context, image: Any) -> Optional[Dict[str, int]]:
    """兜底：一次 OCR 整个属性数值列，按出现顺序取 6 个数字。"""
    texts = _ocr(context, image, BULK_ATTR_NODE, all_texts=True)
    numbers: List[int] = []
    for text in texts:
        for token in re.findall(r"\d+", text or ""):
            numbers.append(int(token))
    if len(numbers) != 6:
        _log(f"整块 OCR 得到 {len(numbers)} 个数字（期望 6 个）：{texts}")
        return None
    return dict(zip(_ui_attr_order(), numbers))


def _read_attrs(context: Context, image: Any) -> Optional[Dict[str, int]]:
    """识别左侧「生存属性」六维，三级兜底。

    1. 运行时自适应定位 + 逐行 OCR（最稳）
    2. pipeline 里写死的 6 个 ROI + 逐行 OCR
    3. 一次 OCR 整个数值列，按顺序取 6 个数字
    全都失败则返回 None，由调用方回退到账本。
    """
    if image is None:
        return None

    located = _locate_attrs(image)
    if located:
        _log_once("attrs_located", f"属性行使用自适应定位（健康行 y={located['健康'][1]}）")
        attrs = _read_attrs_each(context, image, located)
        if attrs:
            return attrs

    attrs = _read_attrs_each(context, image, None)
    if attrs:
        return attrs

    attrs = _read_attrs_bulk(context, image)
    if attrs:
        _log(f"属性走整块 OCR 兜底成功：{attrs}")
        return attrs

    _log("属性识别三级尝试全部失败，回退账本")
    return None


def _read_character(context: Context, image: Any) -> str:
    """OCR 左侧木牌第一行的角色名（如「小玉」）。认不出来返回空串。

    这一行只在「局内」存在：结算面板上该 ROI 是空的 —— 实测 221 张截图按这个
    ROI 聚类正好分成「7 个角色 + 2 组全空」，所以空结果本身也可以当
    「已经离开答题界面」的旁证。
    """
    if image is None:
        return ""
    text = _ocr(context, image, CHARACTER_NODE)
    return (text or "").strip()


def _opening_attrs(
    context: Context, image: Any, ocr_attrs: Dict[str, int], question: int
) -> Dict[str, int]:
    """开局（第 1 题）用「角色」锁死初始六维。

    为什么可信：题号 0 只可能是本局第 1 题，此时属性还没被任何选项改动过，
    所以面板上一定是角色的初始六维；反过来，中途接手一局时第一个事件属于别的
    阶段，题号不会是 0。

    三档处理，越靠前越保守：
      · 属性 OCR 全失败（attrs 为空，账本也为空）→ 直接用角色初值，这是主要的修复点
      · OCR 与角色完全一致 → 记一行日志
      · 只差一个属性 → 判为 OCR 读错一位，按角色纠正
      · 差两处以上 → 判为「中途接手」，信任 OCR，只记录不一致
    """
    if STATE.char_checked or question != 0:
        return ocr_attrs
    STATE.char_checked = True

    name = _read_character(context, image)
    vector = logic.character_attrs(name) if name else None
    STATE.character = name
    if not vector:
        _log(f"开局：角色行 OCR 得到「{name}」，未匹配到 7 个角色，初值仍以属性 OCR 为准")
        return ocr_attrs

    if not ocr_attrs:
        _log(f"开局：角色={name}，属性 OCR 不可用 → 用角色初值锁死六维 {vector}")
        return vector
    if ocr_attrs == vector:
        _log(f"开局：角色={name}，与属性 OCR 完全一致 {vector}")
        return ocr_attrs

    diff = {k: (ocr_attrs.get(k), vector[k]) for k in vector if ocr_attrs.get(k) != vector[k]}
    if len(diff) == 1:
        _log(f"开局：角色={name}，属性 OCR 有 1 处偏差 {diff} → 按角色纠正为 {vector}")
        return vector
    _log(f"开局：角色={name}，与属性 OCR 有 {len(diff)} 处不一致 {diff} → 判为中途接手，按 OCR 走")
    return ocr_attrs


def _locate_question(image: Any) -> Optional[List[int]]:
    """自适应定位题干：扫描黄色文字行，返回 [x, y, w, h]。

    只做降采样扫描（每 3 行、每 2 列取一个像素），既不需要 numpy，也能在离线测试里跑。
    过滤条件来自对真实截图的像素实测：
      - 题干是黄字（R>160, G>120, B<115）
      - 位于画面中部（y 在 20%~75% 高度、x 在右侧 75% 宽度），可排除左上角的积分牌与顶部标题
    定位失败时返回 None，调用方回退到 pipeline 里写死的 ROI。
    """
    if image is None:
        return None
    try:
        h = len(image)
        w = len(image[0])
    except (TypeError, IndexError):
        return None
    if h < 100 or w < 200:
        return None

    step_y, step_x = 3, 2
    mid_x = int(w * 0.25)
    y_lo, y_hi = int(h * 0.20), int(h * 0.75)
    # 单行黄像素阈值：按采样密度折算，避免噪点被当成一行文字
    thr = max(6, int(((w - mid_x) / step_x) * 0.02))

    rows = []  # (y, xmin, xmax)
    for y in range(0, h, step_y):
        if not (y_lo < y < y_hi):
            continue
        row = image[y]
        xmin, xmax = w, -1
        for x in range(mid_x, w, step_x):
            px = row[x]
            if int(px[2]) > 160 and int(px[1]) > 120 and int(px[0]) < 115:
                if x < xmin:
                    xmin = x
                if x > xmax:
                    xmax = x
        if xmax >= 0 and ((xmax - xmin) / step_x) >= thr:
            rows.append((y, xmin, xmax))

    if not rows:
        return None

    # 把连续的行合并成区间，取最高的一段（题干通常 1~2 行，比标题更"厚"）
    # 合并阈值放宽到 6 个采样步长，以容忍多行题干之间的行距（否则会把一行行拆开）
    ranges = []
    start = rows[0][0]
    prev = rows[0][0]
    for y, _, _ in rows[1:]:
        if y - prev > step_y * 6:
            ranges.append((start, prev))
            start = y
        prev = y
    ranges.append((start, prev))

    y0, y1 = max(ranges, key=lambda r: r[1] - r[0])
    xs = [(xmin, xmax) for y, xmin, xmax in rows if y0 <= y <= y1]
    x_lo = min(p[0] for p in xs)
    x_hi = max(p[1] for p in xs)
    pad = 8
    return [
        max(0, x_lo - pad),
        max(0, y0 - pad),
        (x_hi - x_lo) + pad * 2,
        (y1 - y0) + pad * 2,
    ]


def _union_roi(a: List[int], b: List[int]) -> List[int]:
    """取两个 ROI 的并集。

    自适应定位有时只框住题干的一行（实测出现过宽 496/高 37、而实际是 680/66），
    与固定 ROI 取并集就不会把第二行截掉。
    """
    x0 = min(a[0], b[0])
    y0 = min(a[1], b[1])
    x1 = max(a[0] + a[2], b[0] + b[2])
    y1 = max(a[1] + a[3], b[1] + b[3])
    return [x0, y0, x1 - x0, y1 - y0]


def _locate_options(image: Any) -> Optional[List[List[int]]]:
    """自适应定位 4 个选项行：扫描画面中下部的白色文字，返回 4 个点击矩形。

    选项文字是白字、位于中部偏下，左侧属性区被 x 阈值排除、顶部标题被 y 阈值排除。
    只有当恰好找到 4 行时才返回，否则回退到 adventure_ui.json 里写死的坐标。
    """
    if image is None:
        return None
    try:
        h = len(image)
        w = len(image[0])
    except (TypeError, IndexError):
        return None
    if h < 100 or w < 200:
        return None

    step_y, step_x = 3, 2
    mid_x = int(w * 0.28)
    y_lo, y_hi = int(h * 0.35), int(h * 0.90)
    thr = max(10, int(((w - mid_x) / step_x) * 0.03))

    rows = []
    for y in range(y_lo, y_hi, step_y):
        row = image[y]
        xmin, xmax = w, -1
        for x in range(mid_x, w, step_x):
            px = row[x]
            if int(px[0]) > 150 and int(px[1]) > 150 and int(px[2]) > 150:
                if x < xmin:
                    xmin = x
                if x > xmax:
                    xmax = x
        if xmax >= 0 and ((xmax - xmin) / step_x) >= thr:
            rows.append((y, xmin, xmax))

    if not rows:
        return None

    ranges = []
    start = prev = rows[0][0]
    for y, _, _ in rows[1:]:
        if y - prev > step_y * 6:
            ranges.append((start, prev))
            start = y
        prev = y
    ranges.append((start, prev))

    if len(ranges) != 4:
        _log(f"选项行自适应定位得到 {len(ranges)} 行（期望 4 行），回退固定坐标")
        return None

    boxes = []
    for y0, y1 in ranges:
        center = (y0 + y1) // 2
        boxes.append([int(w * 0.28), center - 22, int(w * 0.42), 44])
    return boxes


def _locate_attrs(image: Any) -> Optional[Dict[str, List[int]]]:
    """自适应定位左侧「生存属性」面板的六维数值行。

    面板自上而下共 7 行（角色 + 六维），因此取扫描到的最后 6 行。
    行数不足 6 就放弃，回退到 pipeline 里的固定 ROI。
    """
    if image is None:
        return None
    try:
        h = len(image)
        w = len(image[0])
    except (TypeError, IndexError):
        return None
    if h < 100 or w < 200:
        return None

    step_y, step_x = 3, 2
    right_x = int(w * 0.30)
    y_lo, y_hi = int(h * 0.28), int(h * 0.92)
    thr = max(6, int((right_x / step_x) * 0.02))

    rows = []
    for y in range(y_lo, y_hi, step_y):
        row = image[y]
        count = 0
        for x in range(0, right_x, step_x):
            px = row[x]
            if int(px[0]) > 150 and int(px[1]) > 150 and int(px[2]) > 150:
                count += 1
        if count >= thr:
            rows.append(y)

    if not rows:
        return None

    ranges = []
    start = prev = rows[0]
    for y in rows[1:]:
        if y - prev > step_y * 6:
            ranges.append((start, prev))
            start = y
        prev = y
    ranges.append((start, prev))

    if len(ranges) < 6:
        _log(f"属性行自适应定位只找到 {len(ranges)} 行（期望 ≥6），回退固定坐标")
        return None

    # 行序必须与界面自上而下的顺序一致，因此从 adventure_ui.json 的 attr_rows 取键顺序
    # （logic.ATTRS 的顺序是另一套，直接用会错位）
    order = list((_ui().get("layout") or {}).get("attr_rows", {}).keys())
    if len(order) != 6:
        _log("adventure_ui.json 的 attr_rows 不足 6 项，跳过属性自适应定位")
        return None

    result: Dict[str, List[int]] = {}
    for name, (y0, y1) in zip(order, ranges[-6:]):
        center = (y0 + y1) // 2
        result[name] = [int(w * 0.103), center - 14, int(w * 0.040), 28]
    return result


def _is_result_panel(context: Context, image: Any) -> bool:
    """判断当前是否停在「结果面板」（答完一题后需要点「继续冒险」才能进下一题）。

    复用 pipeline 里的模板匹配节点，命中即认为结果面板还在。
    """
    # 不能用「继续冒险」那个模板：它在答题页的分数（0.846）比真结算页（0.766）
    # 还高，阈值怎么调都会把答题页判成结算页 → 每 0.1 秒点一次 → 自锁乱点。
    # 改用结算页独有的文案（冒险成功 / 冒险失败 / 直降为0 / 结束冒险）。
    try:
        pairs = _texts_and_boxes(_ocr_detail(context, image, RESULT_NODE)) or []
    except Exception as exc:  # noqa: BLE001
        _log(f"结果面板检测失败：{type(exc).__name__}: {exc}")
        return False
    if not pairs:
        return False
    text = "".join(t for t, _ in pairs)
    return bool(_result_mark(text))


def _match_event(question: str) -> Optional[str]:
    if not question:
        return None
    best: Optional[str] = None
    best_score = 0
    for name, feature in (_ui().get("events") or {}).items():
        score = 0
        for pattern in feature.get("match") or []:
            try:
                hit = re.search(pattern, question) is not None
            except re.error:
                hit = pattern in question
            if hit:
                score += 1
        if score > best_score:
            best, best_score = name, score
    return best


def _read_options(context: Context, image: Any) -> List[str]:
    """读 4 行选项文本。

    实测过一次读错：第一行正文「送唐僧去看大夫」只拿到一个字「厦」。用同一帧的重放
    验证过，固定 ROI 本身没问题（位置、清晰度都对，四种 ROI/only_rec 组合都能读对），
    所以原因不是坐标，而是那一帧的 OCR **返回了多段、而代码只取了第一段**——第一段
    就是行首那个圆形项目符号被识别成一个字。

    对策三条，都不改变点击位置（点击框由 `_locate_options` 另外自适应算）：
      1. 取回全部文本，**选最长的一段**（选项正文一定比符号长）；
      2. 若最长的一段仍然只有 1 个字，用 `only_rec=True` 把这个 ROI 整条再读一次
         （跳过检测阶段，避免符号被单独框出来）；
      3. 多段或重读时打日志，便于下次复核。
    """
    out: List[str] = []
    for i in range(1, 5):
        node = OPTION_NODE_FMT.format(i)
        texts = _ocr(context, image, node, all_texts=True)
        good = [t for t in texts if t and len(t.strip()) >= 2] or list(texts)
        picked = max(good, key=len) if good else ""
        if len(picked.strip()) < 2:
            retry = _ocr(
                context,
                image,
                node,
                all_texts=True,
                override={
                    node: {
                        "recognition": {
                            "type": "OCR",
                            "param": {"roi": _OPTION_ROI[i], "only_rec": True},
                        }
                    }
                },
            )
            if retry:
                cand = max(retry, key=len)
                if len(cand.strip()) > len(picked.strip()):
                    picked = cand
            _log(f"选项{i} 只读到「{picked}」，已用 only_rec 重读")
        if len(texts) > 1:
            _log(f"选项{i} 识别到多段 {texts} -> 取最长「{picked}」")
        out.append(picked)
    return out


def _match_event_by_options(option_texts: List[str]) -> Optional[str]:
    name = logic.match_event_by_options(_events(), option_texts, OPTION_MATCH_THRESHOLD)
    if name:
        _log(f"按选项文本匹配到「{name}」")
    else:
        _log(f"选项文本匹配度不足，按未知事件处理：{option_texts}")
    return name


def _looks_like_question(question: str, option_texts: List[str]) -> bool:
    """判断当前是否真的停在答题界面。

    判据（满足任一即可）：
      1. 识别到至少 3 个非空选项——答题界面固定 4 个选项，这是最强特征；
      2. 题干含「你会」或以「_」结尾——题干特征。
    之所以不要求两者同时成立：题干是两行文字，OCR 偶尔只读到其中一行，
    若因此否决整个判断，就会把正常题目也挡掉（实测踩过这个坑）。
    """
    non_empty = sum(1 for t in option_texts if t and t.strip())
    if non_empty >= 3:
        return True
    if not question:
        return False
    return ("你会" in question) or question.rstrip().endswith("_")


def _collect(
    question: str,
    attrs: Optional[Dict[str, int]],
    option_texts: Optional[List[str]] = None,
    image: Any = None,
) -> None:
    """记录未知事件的题干与 4 行选项文本，供后续补进 adventure_ui.json。"""
    record = {
        "time": time.strftime("%Y-%m-%d %H:%M:%S"),
        "question": question,
        "options_ocr": option_texts or [],
        "attrs": attrs or STATE.attrs,
        "has_image": image is not None,
    }
    _log(f"未知事件，已记录：{question[:60]}…")
    try:
        _ensure_dirs()
        with open(COLLECTED_PATH, "a", encoding="utf-8") as f:
            f.write(json.dumps(record, ensure_ascii=False) + "\n")
    except Exception as exc:
        _log(f"写入采集记录失败：{exc}")


# 结算识别专用节点（pipeline 里 ROI 放大到题干+选项+按钮）
RESULT_NODE = "生存大冒险_结算识别"
# check 阶段只认「真的结算了」（成功/失败/直降），不能含「结束冒险」——
# 那只是按钮文字，按钮还在时把它当结算标记会提前收工。
_CHECK_MARKS = ("冒险成功", "冒险失败", "直降为0")


PANEL_FILE = os.path.join(LOG_DIR, "panel.md")
# 同一题「刚点过」的跳过上限（秒级轮询一次）。
# 实测：点完选项后游戏要 3~10 秒才把界面切走，上限太小会在切走前重新决策，
# 同一题的条目就会重复贴进面板；上限太大则万一真点空了要等更久才重试。
_REPEAT_LIMIT = 12


_PANEL_LAST: list = []


def _panel(text: str) -> None:
    """把当前进度写到 panel.md。

    pipeline 里「读题」与「结算」节点的 `focus` 指向这个文件，
    MFA 收到节点事件时会读取文件内容贴进日志面板 —— 这是 agent 的
    stdout 之外，唯一的「动态文本进面板」通路。

    同一局面被重复决策（答题动画没结束时常见）时内容一模一样，
    这里直接跳过，免得面板刷出两条一样的。
    """
    body = text.rstrip()
    if _PANEL_LAST and _PANEL_LAST[0] == body:
        return
    _PANEL_LAST[:] = [body]
    try:
        os.makedirs(os.path.dirname(PANEL_FILE), exist_ok=True)
        with open(PANEL_FILE, "w", encoding="utf-8", newline="\n") as fp:
            # 空内容写成真正的空文件：结果面板那一圈会调用 _panel("")，
            # 若写成 "\n"，focus 仍会贴出一个空条，看着还是"多了一条"。
            fp.write(body + "\n" if body else "")
    except Exception:
        pass


def _result_mark(text: str) -> str:
    """结算面板的特征文案。认到就说明这一局已经结束，任务该收工了。"""
    body = text or ""
    for one in _CHECK_MARKS:
        if one in body:
            return one
    hit = re.search(r"获得\s*\d+\s*积分", body)
    return hit.group(0) if hit else ""


def _click_end_adventure(context: Context, image: Any) -> bool:
    """结算面板上找「结束冒险」按钮点掉，认不到就返回 False（绝不阻塞收工）。

    这活原来是 pipeline「结算」节点 click 阶段干的。挪进 agent 是为了点完
    当场就能停任务，不用再绕答题循环一圈。
    """
    if STATE.result_clicked:
        return True
    pairs = _texts_and_boxes(_ocr_detail(context, image, RESULT_NODE)) or []
    for text, box in pairs:
        if "结束冒险" in (text or "") and box:
            bx, by, bw, bh = list(box)[:4]
            try:
                _wait_stable(context)   # 动画停下再点
                context.tasker.controller.post_click(
                    int(bx) + int(bw) // 2, int(by) + int(bh) // 2
                ).wait()
                finish_mouse_operation(context.tasker.controller)
            except Exception as exc:               # noqa: BLE001
                _log(f"点「结束冒险」失败（{type(exc).__name__}: {exc}），跳过，直接收工")
                return False
            STATE.result_clicked = True
            _log(f"结算面板：点「{text.strip()}」")
            return True
    return False


def _log_result(context: Context, question: str, mark: str) -> None:
    """结算面板的统一收尾日志：对账、上帝模式对比，整局只收尾一次。

    结算画面每帧都会被识别到，pipeline 也可能多绕几圈，
    所以第一件事就是拦重复调用 —— 否则「识别到冒险失败」会刷一串。
    """
    # 两个节点（结算 click / 结算确认 check）会同时进来，单靠 finished 布尔量
    # 会在检查与置位之间被另一个线程钻过去，所以用锁把「判断+置位」做成原子操作。
    with _RESULT_LOCK:
        if STATE.finished:
            return
        STATE.finished = True
    managed_checkpoint = getattr(STATE, 'management_checkpoint', None)
    if managed_checkpoint is not None:
        from script_task import write_status
        write_status(managed_checkpoint, 'success', 'adventure_finished')
    if STATE.score_by_q:
        mine = STATE.total_score()
        hit = re.search(r"获得\s*(\d+)\s*积分", question or "")
        if STATE.start_question:
            actual = f"实测整局 {int(hit.group(1))} 分｜" if hit else ""
            _log(f"本局结束：{actual}接管后预计 {mine} 分（{len(STATE.score_by_q)} 题）")
        elif hit:
            real = int(hit.group(1))
            tail = "一致" if real == mine else f"差 {real - mine:+d}"
            _log(f"本局结束：实测 {real} 分｜预计 {mine} 分（{tail}）")
        else:
            _log(f"本局结束：预计 {mine} 分（{len(STATE.score_by_q)} 题）")
    # 题序按题号顺序展平：stage_seen 是 {阶段: [事件名,...]}，
    # 阶段按 1..5 从小到大拼起来就是本局已答题目的真实顺序。
    answered = []
    _seen = getattr(STATE, "stage_seen", None) or {}
    if isinstance(_seen, dict):
        for _st in sorted(_seen):
            answered.extend(_seen[_st])
    else:
        answered = list(_seen)
    god_line = ""
    if answered and STATE.policy is None and not getattr(STATE, "god_logged", False):
        STATE.god_logged = True
        try:
            if len(answered) < 10:
                god_line = f"上帝视角　本局只答了 {len(answered)} 题，无法对比"
            else:
                got = logic.seq_plan(_events(), answered,
                                     STATE.initial_attrs or STATE.attrs,
                                     0, answered[0])
                if got and got[1] is not None:
                    god = float(got[1])
                    mine2 = STATE.total_score()
                    god_line = (f"上帝视角　最优 {god:.0f} 分｜本局 {mine2} 分"
                                f"｜差距 {mine2 - god:+.0f} 分")
                else:
                    god_line = "上帝视角　本局题序不完整，无法对比"
        except Exception as exc:                   # noqa: BLE001
            god_line = f"上帝视角　计算失败（{type(exc).__name__}: {exc}）"
        if god_line:
            _log(god_line)
    scope = "接管后预计" if STATE.start_question else "预计"
    panel = (f"**本局结束**：识别到「{mark}」｜{scope} {STATE.total_score()} 分\n\n"
             f"六维　{'　'.join(f'{k} {v}' for k, v in STATE.attrs.items())}")
    if god_line:
        panel += "\n\n" + god_line
    _panel(panel)
    _log(f"识别到「{mark}」，本局结束，任务收工")
    if STATE.policy is None:
        logic.save_exact_cache()


def _apply(attrs: Dict[str, int], gains: Dict[str, int]) -> Dict[str, int]:
    out = dict(attrs)
    for key, delta in (gains or {}).items():
        out[key] = int(out.get(key, 0)) + int(delta)
    return out


# --------------------------------------------------------------------------- #
# 初始化属性（由 interface.json 的输入项注入）
# --------------------------------------------------------------------------- #
def _find_close_button(image):
    """在右上区域找红叉关闭按钮：取红色像素最密的一小块。

    各界面红叉位置不一样（采集在 1105,42；时光之舟在 1015,148），所以不去
    猜固定坐标。红叉是实心红圆 + 白叉，红色像素远多于别处的红字，取最大簇
    就是它。
    """
    shape = getattr(image, "shape", None)
    if shape is None or len(shape) < 2:
        return None
    height, width = int(shape[0]), int(shape[1])
    cell = 10
    counts = {}
    # 红叉在最右侧一竖条里，但各界面位置差得远：采集 1113、时光之舟 1031、
    # 航海面板 881、翅膀面板 914，所以起点只能放到 0.76。工具栏右侧那些红色
    # 图标是实心的、红叉是空心的，靠下面那一步区分。
    for y in range(0, int(height * 0.30), 2):
        row = image[y]
        for x in range(int(width * 0.76), width, 2):
            pixel = row[x]
            if int(pixel[2]) > 170 and int(pixel[1]) < 85 and int(pixel[0]) < 85:
                key = (y // cell, x // cell)
                counts[key] = counts.get(key, 0) + 1
    if not counts:
        return None
    key = max(counts, key=counts.get)
    if counts[key] < 20:
        return None
    # 格子中心只有 10px 精度，红叉直径才 ~34px，偏一点就点空。
    top, left = key[0] * cell, key[1] * cell
    sum_x = sum_y = total = 0
    for y in range(max(0, top - cell), min(height, top + 2 * cell)):
        row = image[y]
        for x in range(max(0, left - cell), min(width, left + 2 * cell)):
            pixel = row[x]
            if int(pixel[2]) > 170 and int(pixel[1]) < 85 and int(pixel[0]) < 85:
                sum_x += x
                sum_y += y
                total += 1
    if not total:
        return (left + cell // 2, top + cell // 2)
    return (sum_x // total, sum_y // total)


# Original 1147 x 720 reference. The current character covers the active
# marker, so only previously completed questions are gold.
_DOT_X0 = 355.0 / 1147
_DOT_STEP = 71.7 / 1147
_DOT_Y = 150.0 / 720
_DOT_COUNT = 10


def _question_from_progress(image) -> int:
    """数进度条上亮金色的圆点 = 本局已经答完几题（也就是当前题号，0 基）。

    中途接管时 pipeline 没法知道用户停在第几题，题号猜错会让之后每题都按错的
    属性需求去选，所以这里直接从界面读数。

    只认「金色圆点」，不认角色头像：当前那一格会被头像盖住，盖住之后就不算
    金色了，所以金色个数天然等于已答题数。头像长什么样（兔子/别的角色、什么
    颜色）都不影响。
    """
    if image is None:
        return 0
    try:
        height, width = int(image.shape[0]), int(image.shape[1])
    except Exception:                          # noqa: BLE001
        return 0
    radius = max(2, int(round(width * 0.006)))
    done = 0
    for i in range(_DOT_COUNT):
        cx = int(round((_DOT_X0 + i * _DOT_STEP) * width))
        cy = int(round(_DOT_Y * height))
        gold = total = 0
        for y in range(cy - radius, cy + radius + 1):
            if y < 0 or y >= height:
                continue
            for x in range(cx - radius, cx + radius + 1):
                if x < 0 or x >= width:
                    continue
                px = image[y, x]
                b, g, r = int(px[0]), int(px[1]), int(px[2])
                total += 1
                if r > 150 and g > 100 and b < 120:
                    gold += 1
        if total and gold * 2 > total:
            done += 1
    return max(0, min(done, _DOT_COUNT))


_ENTRY_RETRY = {}


def _entry_retry(entry_node: str) -> int:
    """计一下这个入口短时间内被调了几次。

    入口重试是正常循环（每轮只挪一步），但动作没生效时
    会一直回来。超过 60 秒算新一轮，避免上一局的计数污染这一局。
    """
    now = time.time()
    count, ts = _ENTRY_RETRY.get(entry_node, (0, 0.0))
    if now - ts > 60.0:
        count = 0
    count += 1
    _ENTRY_RETRY[entry_node] = (count, now)
    return count


@AgentServer.custom_action("adventure_goto_map")
class AdventureGotoMap(CustomAction):
    """从任意界面走回人物大地图：复用项目自带的 navigation 运行时。"""

    def run(self, context, argv) -> bool:
        from navigation import NavigationError
        from navigation.catalog import task_routine
        from navigation.runtime import Navigator
        from script_task import _check, capture

        parameters = {"navigation": {"kind": "screen", "screen": "map"}}
        try:
            routine = task_routine(context, parameters)
        except ValueError as error:
            _log("导航初始化失败：" + str(error))
            return False
        # 只回地图，不需要反复确认界面；压低探测次数和每次操作后的等待。
        # locate_attempts=1：认不出来就立刻走"关窗口"兜底，不再白跑第二轮。
        routine["locate_attempts"] = 1
        routine["settle_ms"] = 200
        # quick 里已经带了 map / world / 暂停 / 设置这几个，这里只补两个
        # 最常停留、又能直接走官方出口的界面。每多一个候选就多 140ms，
        # 42 个候选要 6 秒，7 个候选只要 1 秒。
        routine["fallback"] = ["world", "settings_menu"]
        # 导航库默认做完动作要「反复截图确认画面变了」，最长 10 秒（verify_ms）
        # 或 10 秒（timeout_ms）。回地图这种操作确认个 3 秒足够，超了就按
        # "没确认"处理、交给下一轮重新定位，比干等 10 秒划算。
        for action in routine.get("actions", {}).values():
            action["verify_ms"] = min(int(action.get("verify_ms", 10000)), 3000)
            action["timeout_ms"] = min(int(action.get("timeout_ms", 10000)), 3000)

        def build():
            return Navigator(
                context,
                routine,
                capture=lambda: capture(context),
                check=lambda: _check(context, force=False),
                input_check=lambda: _check(context),
                log=lambda message: _log("[导航] " + message),
            )

        last = None
        closed = 0
        for attempt in range(3):
            try:
                current = build().run()
            except NavigationError as error:
                last = error
                _log("导航失败（第 %d 次）：%s" % (attempt + 1, error))
                if attempt == 2 or closed:
                    break
                # 认不出的界面大多是没收录的活动弹窗或副本场景：前者右上角
                # 有红叉，后者点底部设置再点「返回地图」。点完之后直接回入口
                # 重新判断（入口有世界地图、大地图的快捷路径），比在这里再
                # 跑一轮 locate + 世界地图导航快好几秒。只放行一次，避免
                # 点不掉时来回打转。
                closed += 1
                self._close_window(context)
                # 返回 False 让 pipeline 走 on_error：那个节点会认「返回地图」
                # 并点掉（自己在一帧里完成识别+点击，不跨 Python 调用）。
                return False
            _log("导航完成，当前界面：" + str(current))
            return True
        _log("导航回地图失败：" + str(last))
        return False


def _wait_stable(context, tries: int = 12, gap: float = 0.10, diff: float = 1.2):
    """等画面连续两次几乎一样再返回这一帧；超时就返回最后一帧。

    答题/结算面板是有动画的（选项淡入、积分数字滚动）。动画没停就点击，
    点到的会是上一帧的位置——这正是"乱点、点到领取奖励"的来源。
    """
    prev = None
    last = None
    for _ in range(tries):
        cur = _safe_capture(context)
        if cur is None:
            time.sleep(gap)
            continue
        last = cur
        if prev is not None and cur.shape == prev.shape:
            d = float(abs(cur.astype("int16") - prev.astype("int16")).mean())
            if d <= diff:
                return cur
        prev = cur
        time.sleep(gap)
    return last

def _click_box(context, box) -> bool:
    """点识别框中心，用 swipe 而不是 click。

    post_click 在这个环境里只入队、不产生 touch_down，游戏收不到。
    """
    try:
        x, y, w, h = (int(v) for v in list(box)[:4])
    except Exception:                                 # noqa: BLE001
        return False
    cx, cy = x + w // 2, y + h // 2
    _wait_stable(context)          # 等动画停下再点，否则点到的是上一帧的位置
    try:
        context.tasker.controller.post_swipe(cx, cy, cx, cy, 80).wait()
        _log("点击 (%d, %d)" % (cx, cy))
        return True
    except Exception as error:                        # noqa: BLE001
        _log("点击失败 %s" % error)
        return False



def _safe_capture(context):
    """取一帧，失败返回 None。"""
    try:
        from script_task import capture  # noqa: PLC0415
        return capture(context)
    except Exception as error:                       # noqa: BLE001
        _log("取帧失败：%s" % error)
        return None


def _same(a, b) -> bool:
    """两帧是否几乎一样（平均差 < 3.0）。"""
    if a is None or b is None:
        return False
    if getattr(a, "shape", None) != getattr(b, "shape", None):
        return False
    try:
        import numpy as np  # noqa: PLC0415
        diff = np.abs(a.astype("int16") - b.astype("int16"))
        return float(diff.mean()) < 3.0
    except Exception:                                # noqa: BLE001
        return False


def _watch_still(context, base, seconds: float = 1.0, gap: float = 0.2) -> bool:
    """连续看 seconds 秒，期间每一帧都和 base 一样才算「界面没变化」。

    只看一眼容易被动画/过场骗过去（弹窗正在关，那一帧还没画完）。
    """
    if base is None:
        return False
    deadline = time.time() + seconds
    while time.time() < deadline:
        time.sleep(gap)
        if not _same(base, _safe_capture(context)):
            return False
    return True


def _find_toolbar_arrow(image):
    """在右上角工具栏里找展开/收起菜单的三角箭头，返回 (x, y) 或 None。

    之前是按 (0.750w, 0.076h) 硬算一个点，屏幕最左边
    还有一个圆形黄色按钮形状也像箭头。这里只在右上角
    那一块里做模板匹配，找不到就不点。
    """
    if image is None or getattr(image, "shape", None) is None:
        return None
    try:
        import cv2 as _cv2
        import numpy as _np
        tpl_path = os.path.join(_ROOT, "resource", "base", "image", "survival", "arrow.png")
        tpl = _cv2.imdecode(_np.fromfile(tpl_path, dtype=_np.uint8), _cv2.IMREAD_COLOR)
    except Exception as error:                        # noqa: BLE001
        _log("入口：读箭头模板失败 %s" % error)
        return None
    if tpl is None:
        return None
    h, w = image.shape[:2]
    x0, y0 = int(round(w * 0.70)), int(round(h * 0.0))
    x1, y1 = int(round(w * 0.80)), int(round(h * 0.12))
    sub = image[y0:y1, x0:x1]
    if sub.size == 0:
        return None
    best_score, best_pt = 0.0, None
    for scale in (0.85, 0.9, 1.0, 1.1):
        tw, th = int(round(tpl.shape[1] * scale)), int(round(tpl.shape[0] * scale))
        if tw < 8 or th < 8 or tw > sub.shape[1] or th > sub.shape[0]:
            continue
        small = _cv2.resize(tpl, (tw, th), interpolation=_cv2.INTER_AREA)
        res = _cv2.matchTemplate(sub, small, _cv2.TM_CCOEFF_NORMED)
        _, score, _, loc = _cv2.minMaxLoc(res)
        if score > best_score:
            best_score = score
            best_pt = (x0 + loc[0] + tw // 2, y0 + loc[1] + th // 2)
    _log("入口：工具栏箭头 best=%.3f at %s" % (best_score, best_pt))
    if best_score < 0.70 or best_pt is None:
        return None
    return best_pt


@AgentServer.custom_action("adventure_entry_route")
class AdventureEntryRoute(CustomAction):
    """定位一次当前界面，直接把入口的 next 改到对应分支。

    原来入口把 4 个判断节点挨个试，每个都要等自己的超时，停在大地图也要
    十几秒。导航运行时本来就是「一帧图逐项识别、命中即返回」，这里直接用它
    的 locate()，再把结果写成入口的下一个节点，省掉全部试探。
    """

    ROUTE = {
        "map": "生存大冒险_展开菜单",
        "survival_week": "生存大冒险_开始冒险",
        "survival_question": "生存大冒险_接管",
    }

    def run(self, context, argv) -> bool:
        from script_task import capture  # noqa: PLC0415

        # 这个入口是通用的：pipeline 用 custom_action_param 告诉它"点开菜单后
        # 该去点哪个图标节点"。生存大冒险、航海寻宝共用同一套红叉/箭头/
        # 世界地图/返回地图的判断。
        # binding 给的是 JSON 字符串（见 _as_dict 的说明），直接走统一的解析。
        conf = _as_dict(getattr(argv, "custom_action_param", None))
        # 整套入口判断（红叉 / 箭头 / 世界地图 / 回地图 / 返回地图）都是通用的，
        # pipeline 用 custom_action_param 指定自己那一份节点名。
        entry_node = str(conf.get("entry_node") or "生存大冒险_入口")
        # 入口是「一步一步往目标挪」的循环点：每轮只做一个动作，做完回来重新判。
        # 一直回来就说明动作没生效，超过 10 轮就放弃，别无限点下去。
        if entry_node == "生存大冒险_入口":
            # 在点击「开始冒险」前载入用户选定的模型，避免文件缺失时消耗一次机会。
            try:
                _selected_policy(_adventure_settings(context))
            except (ImportError, OSError, ValueError) as exc:
                _policy_error(exc)
                from script_task import emit_progress
                emit_progress(getattr(getattr(argv, "task_detail", None), "task_id", None), "failure",
                              reason="adventure_policy_unavailable")
                return False
        retry = _entry_retry(entry_node)
        if retry > 10:
            _log("入口已重试 %d 轮仍没到目标，放弃" % retry)
            return False
        _log("入口第 %d 轮判断" % retry)
        icon_node = str(conf.get("icon_node") or "生存大冒险_点图标")
        map_node = str(conf.get("map_node") or "生存大冒险_回地图")
        back_node = str(conf.get("back_node") or "生存大冒险_返回地图")
        settings_node = str(conf.get("settings_node") or "生存大冒险_点设置")
        big_map_node = str(conf.get("big_map_node") or "生存大冒险_识别大地图")
        arrow_node = str(conf.get("arrow_node") or "生存大冒险_展开菜单")

        # 先抓一帧看右上角有没有红叉：有就是活动面板/弹窗界面，直接点掉最省事，
        # 不用去跑候选界面的识别。红叉用模板匹配（红色 X + 橙边 + 黑圈），
        # 不再按「红色像素最密」猜——那样会把工具栏的红色图标当成叉。
        # 每个任务进场先把截图压到短边 720。盒子默认窗口比例固定 1.5932
        # （940x590 / 1147x720 / 1410x885 都是），短边 720 一缩就必然是
        # 1147x720，pipeline 里按 1147 写的 roi 才站得住。
        # 只设一次：改截图尺寸会触发 MAA 的 Resolution changed 重算，
        # 反复设会闪退。
        # 不再改 controller 的截图尺寸：MFA 停任务时会自己恢复 controller
        # 配置，和截图后处理线程抢着写 image_target_*，12-01 00:14:26 那次
        # 闪退就是这么来的。改成按实际帧尺寸重算 pipeline 里的 roi / target。
        # 必须先取帧再重算：rescale_pipeline 要拿实际宽高算缩放系数，
        # 12-05 01:36 那次把顺序写反了，image 还没赋值就传进去，
        # 每轮都抛 NameError 被吞成「坐标重算失败」，roi 和模板一直是 1147 的。
        image = None
        try:
            image = capture(context)
        except Exception as error:                      # noqa: BLE001
            _log("入口截图失败：" + str(error))
        # 把 MFA 真帧落盘一次，用来核对模板/roi 到底是在什么画面上匹配的。
        if image is not None:
            try:
                import cv2 as _cv2                    # noqa: PLC0415
                _fp = os.path.join(LOG_DIR, "entry_frame.png")
                _im = getattr(image, "image", image)
                if not os.path.isfile(_fp):
                    _cv2.imencode(".png", _im)[1].tofile(_fp)
                    _log("入口：MFA 真帧已存 entry_frame.png %dx%d"
                         % (_im.shape[1], _im.shape[0]))
            except Exception as error:                  # noqa: BLE001
                _log("入口：存帧失败 " + str(error))
        try:
            rescale_pipeline(context, str(conf.get("pipeline") or ""), image)
        except Exception as error:                      # noqa: BLE001
            _log("坐标重算失败：" + str(error))
        close_node = str(conf.get("close_node") or "生存大冒险_识别红叉")
        close_click = str(conf.get("close_click_node") or "生存大冒险_点红叉")
        # 通用导航节点做完事要回本任务入口，否则任务会被当成走完
        self._return_home(context, entry_node, settings_node, back_node, close_click)
        # 先看是不是已经停在目标界面上了。这些界面的右上角都有红叉，
        # 要是先判红叉会把它点掉，白跑一圈重新点进来。
        # panels 是 [{node, target}] 的有序列表，逐个识别，命中就用它的 target 当 next。
        panels: List[Dict[str, Any]] = []
        raw_panels = conf.get("panels")
        if isinstance(raw_panels, list):
            panels = [item for item in raw_panels if isinstance(item, dict)]
        elif conf.get("panel_node"):
            panels = [{"node": conf.get("panel_node"),
                       "target": conf.get("panel_target")}]
        if panels and image is not None:
            for item in panels:
                node = str(item.get("node") or "")
                if not node:
                    continue
                try:
                    panel = context.run_recognition(node, image)
                except Exception as error:              # noqa: BLE001
                    _log("面板识别失败（%s）：%s" % (node, error))
                    continue
                if getattr(panel, "hit", False):
                    panel_target = str(item.get("target") or node)
                    _log("入口：已在「%s」界面，直接继续" % node)
                    return self._route(context, entry_node, "已在目标界面", panel_target)

        # 结算页优先：「返回地图」只在挑战成功/失败的结算页上出现，判据唯一。
        # 放最前面是因为结算页上没有红叉、没开菜单、没有无双和世界图标，
        # 走后面的分支只会空转到 _entry_retry 上限然后任务失败。
        back = str(conf.get("back_node") or "")
        if back and image is not None:
            try:
                found = context.run_recognition(back, image)
                if getattr(found, "hit", False) and getattr(found, "box", None):
                    _log("入口：结算页，点返回地图")
                    _click_box(context, found.box)
                    time.sleep(0.8)
                    return self._route(context, entry_node, "结算页点返回地图", entry_node)
            except Exception as error:                  # noqa: BLE001
                _log("返回地图识别失败：" + str(error))


        # 已经站在本任务自己的界面上就别再点右上角那个叉：竞技场、
        # 斗宠、商店这些界面的右上角是「退出」，点掉人就出去了，下一轮
        # 又判不到、又点图标进来、又看到叉再点，来回进入退出的死循环。
        done_node = str(conf.get("done_node") or "")
        if done_node and image is not None:
            try:
                here = context.run_recognition(done_node, image)
            except Exception as error:                  # noqa: BLE001
                _log("任务界面判据失败：" + str(error))
                here = None
            if getattr(here, "hit", False):
                _log("入口：已在任务界面 → %s" % done_node)
                return self._route(context, entry_node, "已在任务界面", done_node)

        # close_node 传 "-" 表示这个任务的界面上不许点红叉。
        # 迷宫寻宝就是这种：它自己的界面右上角就有一个叉，点了直接退出迷宫，
        # 白跑一趟还得重进。这类任务只能靠 done_node 判断「已经在里面了」。
        allow_close = close_node != "-"

        # 菜单已经展开时（点过箭头但没点图标），画面上就有「福果来」那行字，
        # 直接交给「点图标」，省掉再点一下箭头把菜单关掉的来回。
        if image is not None and allow_close:
            try:
                found = context.run_recognition(close_node, image)
                if getattr(found, "hit", False) and getattr(found, "box", None):
                    # 自己点，不走 pipeline 的 close_click：那个节点是
                    # adventure_close_x，也要再取一帧，来这里已经有一帧了。
                    _log("入口：识别到红叉，直接点掉")
                    _click_box(context, found.box)
                    time.sleep(0.8)
                    return self._route(context, entry_node, "点了红叉", entry_node)
            except Exception as error:                  # noqa: BLE001
                _log("红叉识别失败：" + str(error))
            # pipeline 的模板识别受截图尺寸影响很大（只要 1147），
            # 这里用颜色直接找一遍兜底：找到就自己点掉，
            # 不再给 pipeline 点一次反应的机会。
            hit_points = _find_close_button(image)
            if hit_points:
                AdventureEntryRoute._close_window(context, image)
                _log("入口：颜色兜底点掉红叉 %s" % (hit_points,))
                return self._route(context, entry_node, "颜色点红叉", entry_node)

        menu_node = str(conf.get("menu_node") or "")
        if menu_node and image is not None:
            try:
                opened = context.run_recognition(menu_node, image)
            except Exception as error:                  # noqa: BLE001
                _log("菜单识别失败：%s" % error)
                opened = None
            if getattr(opened, "hit", False):
                _log("入口：菜单已经展开，直接点图标")
                return self._route(context, entry_node, "菜单已展开", icon_node)

        # 已经在副本里（福果来那种没有底部按钮的副本，靠设置退不出去）：
        # 直接认出来，把入口指到副本流程本身，别再折腾导航。
        dungeon = str(conf.get("dungeon_node") or "")
        if dungeon and image is not None:
            try:
                inside = context.run_recognition(dungeon, image)
            except Exception as error:                  # noqa: BLE001
                _log("副本识别失败：%s" % error)
                inside = None
            if getattr(inside, "hit", False):
                _log("入口：已经在副本内，直接开始")
                return self._route(context, entry_node, "在副本内",
                                   str(conf.get("dungeon_target") or icon_node))

        # 没有红叉就只剩两种可能：停在人物大地图（工具栏上有金色箭头），
        # 或者停在别的界面。
        #
        # 这里不再用模板匹配。模板带着裁剪时的背景色，换一张地图分数就掉到
        # 阈值以下（须弥山是浅蓝天空、普通野外是暗红岩石），而地图上别处的
        # 金色图标反而能过线 —— 22:39 那次就误命中了须弥山中间那棵金树
        # (573, 360)。这颗箭头在所有地图上都在同一相对位置：两种窗口实测
        # 都是 (0.750w, 0.076h)，直接按比例点。
        target, reason = map_node, "没认出来"
        if image is not None and getattr(image, "shape", None) is not None:
            height, width = int(image.shape[0]), int(image.shape[1])
            pt = _find_toolbar_arrow(image)
            # 配了 map_done_node 的任务（比如切换存档）在主线地图上不点箭头，
            # 直接交给那个节点接着做。认出箭头就说明人已经站在主线地图了。
            map_done = str(conf.get("map_done_node") or "")
            if map_done and pt is not None:
                _log("入口：已在主线地图 → %s" % map_done)
                return self._route(context, entry_node, "已在主线地图", map_done)
            if pt is None:
                return self._route(context, entry_node, "右上角没看到箭头", settings_node)
            cx, cy = pt
            try:
                _wait_stable(context)   # 动画停下再点
                context.tasker.controller.post_click(cx, cy).wait()
            except Exception as error:                  # noqa: BLE001
                _log("点箭头失败：" + str(error))
            # 菜单是弹出动画，0.5 秒时图标往往还没画出来，直接去点必然扑空。
            # 这里一直等到 menu_node 真的命中（最多 4 秒），再交给 icon_node。
            if menu_node:
                waited = 0.0
                opened = False
                for _ in range(20):
                    time.sleep(0.2)
                    waited += 0.2
                    frame = capture(context)
                    if frame is None:
                        continue
                    try:
                        hit = context.run_recognition(menu_node, frame)
                    except Exception:                   # noqa: BLE001
                        hit = None
                    if getattr(hit, "hit", False):
                        opened = True
                        break
                if opened:
                    _log("入口：箭头点开菜单，等 %.1f 秒确认图标已出现" % waited)
                else:
                    _log("入口：点了箭头但 %.1f 秒内没等到菜单图标" % waited)
            else:
                time.sleep(0.8)
            target, reason = icon_node, "已点开菜单"
        # 停在世界地图（云海）时，南瞻部洲入口就在画面下方。导航库那条
        # Nav_WorldNanzhan 也是点这个框，但它要额外走一遍「等条件就绪 + 点完
        # 再反复确认 3 秒」，实测 4 秒；这里直接识别框中心点掉，随后让
        # 「识别大地图」去确认，失败会自己回退到回地图。
        if target == map_node:
            try:
                town = context.run_recognition("Nav_WorldNanzhan", image)
                box = getattr(town, "box", None) if town is not None else None
                if getattr(town, "hit", False) and box:
                    bx, by, bw, bh = (int(v) for v in box[:4])
                    cx, cy = bx + bw // 2, by + bh // 2
                    _log("入口：在世界地图，点南瞻部洲 (%d, %d)" % (cx, cy))
                    try:
                        _wait_stable(context)   # 动画停下再点
                        context.tasker.controller.post_click(cx, cy).wait()
                    except Exception as error:          # noqa: BLE001
                        _log("点南瞻部洲失败：" + str(error))
                    time.sleep(1.2)
                    target, reason = big_map_node, "世界地图已点南瞻部洲"
            except Exception as error:                  # noqa: BLE001
                _log("世界地图识别失败：" + str(error))
        # 还是认不出来：多半是停在须弥山 / 副本 / 挑战结果页。
        # 挑战成功/失败页上没有齿轮，但页面上本来就有「返回地图」——先认一次，
        # 命中就直接交给「返回地图」节点点掉，省掉「点设置 + 等 1.5 秒」那一趟。
        if target == map_node and image is not None:
            try:
                back = context.run_recognition(back_node, image)
                if getattr(back, "hit", False) and getattr(back, "box", None):
                    target, reason = back_node, "有返回地图"
            except Exception as error:                  # noqa: BLE001
                _log("返回地图识别失败：" + str(error))
        # 没有「返回地图」才点底部齿轮：菜单里的「返回地图」直接回人物大地图
        # （南瞻部洲），副本 / 须弥山走这条。
        if target == map_node:
            target, reason = settings_node, "点设置再返回地图"
        return self._route(context, entry_node, reason, target)

    @staticmethod
    def _return_home(context, entry_node, settings_node, back_node, close_click):
        """把通用导航节点接回本任务入口。

        通用节点（点红叉 / 点设置 / 返回地图）是几个任务共用的，
        它们自己不知道该回哪一个入口。不接回去的话，MAA 执行完
        那一个节点就把任务当成走完、直接返回成功 —— 09:00 那次
        「点设置」一跑完任务就 Succeeded 就是这个原因。
        """
        overrides = {}
        for node_name in (close_click, settings_node, back_node):
            if node_name:
                overrides[node_name] = {"next": [entry_node]}
        if not overrides:
            return
        try:
            done = context.override_pipeline(overrides)
            _log("入口：通用节点接回 %s（%s）"
                 % (entry_node, "成功" if done else "失败"))
        except Exception as error:                      # noqa: BLE001
            _log("入口：接回失败 %s" % error)


    @staticmethod
    def _route(context, entry_node, why, target):
        # target 指回入口自己就是自锁：MAA 会反复执行入口、什么都不点。
        # 这时候别动 next，让 pipeline 里写死的 next 生效。
        if not target or target == entry_node:
            _log("入口定位：%s → 原地（不覆盖 next）" % why)
            return True
        done = context.override_pipeline({entry_node: {"next": [target]}})
        _log("入口定位：%s → %s（覆盖%s）" % (why, target, "成功" if done else "失败"))
        return True


    @staticmethod
    def _close_window(context, image=None) -> bool:
        """找右上角的红叉并点掉，找不到返回 False。

        各任务的叉位置不一样（生存大冒险 1105,32 / 须弥山 905,60），
        所以用颜色搜而不是写死坐标：右上角那一块里哪片最红就是它。
        """
        if image is None:
            image = _safe_capture(context)
        if image is None:
            return False
        points = _find_close_button(image)
        if not points:
            _log("红叉：没找到")
            return False
        controller = context.tasker.controller
        for spot in points[:2]:
            try:
                _wait_stable(context)   # 动画停下再点
                controller.post_click(int(spot[0]), int(spot[1])).wait()
            except Exception as error:      # noqa: BLE001
                _log("点红叉失败：%s" % error)
                return False
            time.sleep(0.4)
        _log("红叉：点了 %d 次" % min(len(points), 2))
        return True


@AgentServer.custom_action("adventure_click_settings")
class AdventureClickSettings(CustomAction):
    """点底部齿轮「设置」。

    「返回地图」按钮有两种出现方式：挑战成功/失败页上直接有这一个按钮；
    副本内要先点设置，弹出的设置菜单里才有。所以入口先直接找「返回地图」，
    找不到再来这里点设置。
    """

    def run(self, context, argv) -> bool:
        image = getattr(argv, "image", None)
        shape = getattr(image, "shape", None)
        height, width = (shape[0], shape[1]) if shape is not None and len(shape) >= 2 else (720, 1147)
        box = list(getattr(argv, "box", []) or [])
        if len(box) >= 4 and box[2] > 0 and box[3] > 0:
            x = int(box[0]) + int(box[2]) // 2
            y = int(box[1]) + int(box[3]) // 2
        else:
            x = int(round(width * 0.606))
            y = int(round(height * 0.935))
        _log("没找到「返回地图」，点底部设置 (%d, %d)" % (x, y))
        _wait_stable(context)   # 动画停下再点
        context.tasker.controller.post_click(x, y).wait()
        # 设置菜单是滑入动画，睡够再交棒，否则「返回地图」那一步会 OCR 落空。
        time.sleep(1.5)
        return True


@AgentServer.custom_action("adventure_takeover")
class AdventureTakeover(CustomAction):
    """用户已经手动进了冒险：把上一轮残留的局内状态清干净，按界面进度条定题号。"""

    def run(self, context: Context, argv: CustomAction.RunArg) -> bool:
        image = getattr(argv, "image", None)
        if image is None:
            # Maa CustomAction.RunArg has no image. The task already captured
            # this page before the direct takeover node, with no intervening input.
            try:
                image = context.tasker.controller.cached_image
            except (AttributeError, RuntimeError):
                image = None
        question = _question_from_progress(image)
        job = getattr(getattr(argv, "task_detail", None), "task_id", None)
        if not _start_adventure(_adventure_settings(context), question, job=job):
            return False
        if STATE.policy is not None and question:
            _log("本局从中途接管，强化学习仅使用可见属性及接管后的得分、已答题目。")
        _log(f"接管进行中的一局：进度条读到第 {question + 1} 题，题号按 {question} 记")
        return True


# --------------------------------------------------------------------------- #
# 初始化属性（由 interface.json 的输入项注入）
# --------------------------------------------------------------------------- #
@AgentServer.custom_action("adventure_click_icon")
class AdventureClickIcon(CustomAction):
    """点活动菜单里的「生存大冒险」图标。

    菜单里的图标位置不固定（活动增减会重排），所以先让 pipeline 用 OCR 找到
    「生存大冒险」这行文字，再按画面高度往上偏移到图标本体。
    """

    def run(self, context, argv) -> bool:
        box = list(getattr(argv, "box", []) or [])
        if len(box) < 4:
            _log("点图标：没拿到识别框")
            return False
        x, y, w, h = (int(v) for v in box[:4])
        image = getattr(argv, "image", None)
        # 把 MAA 真正喂进来的这一帧原样存下来：识别结果和现场对不上时，
        # 只有这张图能说明到底是谁错了（截图尺寸 / 布局 / 时机）。
        if image is not None and getattr(image, "size", 0):
            try:
                import cv2 as _cv
                dst = os.path.join(_ROOT, "debug", "maze", "click_frame.png")
                os.makedirs(os.path.dirname(dst), exist_ok=True)
                _cv.imencode(".png", image)[1].tofile(dst)
                _log("点图标：MAA 帧 %s 已存 debug/maze/click_frame.png" % (image.shape,))
            except Exception as _e:                  # noqa: BLE001
                _log("点图标：存帧失败 %s" % _e)
        height = image.shape[0] if image is not None else 720
        # 文字框中心到图标中心的距离占画面高度的比例（1147x720 下实测 44px）。
        # 用模板匹配时框已经紧贴图标本体，不需要再往上找，传 offset=0。
        params = _as_dict(getattr(argv, "custom_action_param", None))
        try:
            base = int(params.get("offset", 44) or 0)
        except (TypeError, ValueError):
            base = 44
        offset = int(round(height * float(base) / 720.0))
        cx, cy = x + w // 2, y + h // 2 - offset
        _wait_stable(context)   # 动画停下再点
        context.tasker.controller.post_click(cx, cy).wait()
        _log(f"点图标：文字框 {box} → 点击 ({cx}, {cy})")
        return True


@AgentServer.custom_action("adventure_weekday_gate")
class AdventureWeekdayGate(CustomAction):
    """只在指定的星期几执行任务，其他日子直接结束。

    custom_action_param {"weekday": 0} 表示不限制，1~7 表示周一到周日。
    """

    def run(self, context, argv) -> bool:
        params = _as_dict(getattr(argv, "custom_action_param", None))
        try:
            want = int(params.get("weekday", 0) or 0)
        except (TypeError, ValueError):
            want = 0
        today = datetime.now().isoweekday()
        if want == 0:
            _log(f"执行日检查：今天是周{today}，未限制，继续")
            return True
        if want == today:
            _log(f"执行日检查：今天是周{today}，设定的就是今天，继续")
            return True
        _log(f"执行日检查：今天是周{today}，设定的是周{want}，本任务今天不跑")
        return False


@AgentServer.custom_action("adventure_voyage_done")
class AdventureVoyageDone(CustomAction):
    """航海寻宝收工：把完成语写到文本文件，由 pipeline 节点的 focus 显示到日志窗。

    mode=cleared：清空奖励次数模式（界面上剩余次数已归零）
    mode=once：单次模式（只跑一轮就收工）
    """

    def run(self, context: Context, argv: CustomAction.RunArg) -> bool:
        conf = _as_dict(getattr(argv, "custom_action_param", None))
        mode = str(conf.get("mode") or "once")
        if mode == "cleared":
            msg = "已领完航海寻宝奖励"
        else:
            msg = "已完成本次航海寻宝"
        _log(msg)
        # agent 的 stdout 不进 maafw.log（GUI 日志窗看不到），所以这里另写一份
        # 文本文件，由 pipeline 节点的 focus 把它显示到日志窗。
        try:
            os.makedirs(LOG_DIR, exist_ok=True)
            with open(VOYAGE_DONE_FILE, "w", encoding="utf-8") as handle:
                handle.write(msg + "\n")
        except Exception as exc:               # noqa: BLE001
            _log(f"写提示文件失败（{type(exc).__name__}: {exc}）")
        return True


@AgentServer.custom_action("adventure_daily_done")
class AdventureDailyDone(CustomAction):
    """本日已无可冒险次数（界面上只剩「重新冒险」）：打一条提示，然后收工。"""

    def run(self, context: Context, argv: CustomAction.RunArg) -> bool:
        msg = (
            "本日生存大冒险已完成，如果你想使用点券重新冒险，"
            "请自行消耗点券进入冒险后开始任务"
        )
        _log(msg)
        # agent 的 stdout 不进 maafw.log（GUI 日志窗看不到），所以这里另写一份
        # 文本文件，由 pipeline 节点的 focus 把它显示到日志窗。
        try:
            os.makedirs(LOG_DIR, exist_ok=True)
            with open(DAILY_DONE_FILE, "w", encoding="utf-8") as handle:
                handle.write(msg + "\n")
        except Exception as exc:               # noqa: BLE001
            _log(f"写提示文件失败（{type(exc).__name__}: {exc}）")
        return True

@AgentServer.custom_action("adventure_close_x")
class AdventureCloseX(CustomAction):
    """点右上角红叉。通用导航的「Adventure_点红叉」节点用这个。"""

    def run(self, context, argv) -> bool:
        return AdventureEntryRoute._close_window(context)


def _adventure_settings(context):
    # 接管不经过初始化节点，从相同的实例覆盖中取选项和结算标识。
    from task_catalog import custom_parameters
    return custom_parameters(context.get_node_data("生存大冒险_初始化") or {})


def _selected_policy(param):
    strategy = param.get("strategy", "dp")
    if strategy == "dp":
        return None
    if strategy != "rl":
        raise ValueError("答题策略设置无效。")
    from adventure_policy import load_policy
    return load_policy()


def _policy_error(exc):
    _log(f"无法使用所选答题策略（{exc}）。请重新安装完整客户端或在任务中改选 DP。")


def _start_adventure(param, question=0, *, job=None):
    from script_task import emit_progress
    # Read each resource only once per game and refresh them on the next start.
    _ui.cache_clear()
    _events.cache_clear()
    _LOGGED_ONCE.clear()
    emit_progress(job, 'answer')
    STATE.management_checkpoint = None
    if param.get("management_checkpoint") is not None:
        from script_task import _new_state, write_status
        checkpoint = _new_state(param["management_checkpoint"])
        checkpoint["_job"] = job
        write_status(checkpoint, "running", "adventure_round")
        STATE.management_checkpoint = checkpoint
    try:
        STATE.policy = _selected_policy(param)
    except (ImportError, OSError, ValueError) as exc:
        _policy_error(exc)
        if STATE.management_checkpoint is not None:
            write_status(STATE.management_checkpoint, "fatal", "adventure_policy_unavailable")
        else:
            emit_progress(job, 'failure', reason='adventure_policy_unavailable')
        return False

    STATE.attrs = {name: n for name in logic.ATTRS if (n := _to_int(param.get(name))) is not None}
    STATE.start_question = STATE.question = question
    STATE.stage_seen = {}
    STATE.strategy_logged = STATE.idle_warned = STATE.god_logged = False
    STATE.last_progress_ts = time.monotonic()
    STATE.character = ""
    STATE.char_checked = False
    STATE.initial_attrs = {}
    STATE.table_cost = 0.0
    STATE.score_by_q = {}
    STATE.finished = STATE.result_clicked = False
    STATE.clicked_key = ()
    STATE.answer_detail = None
    STATE.repeat_count = 0
    if STATE.policy is not None:
        # 切换至 RL 时释放上一局常驻的 DP 表，不搭载另一套决策器。
        logic.reset_exact_memo()
        _log(f"答题策略为强化学习（PPO，训练 {STATE.policy.steps:,} 步）。")
    else:
        if _hook is not None:
            try:
                _hook.reset()
            except Exception:
                pass
        _log(f"答题策略为 DP（动态规划），当前常驻 {logic.exact_stats()[0]:,} 个状态。")
    if STATE.attrs:
        _log(f"账本初始化（来自输入项）：{STATE.attrs}")
    return True


@AgentServer.custom_action("adventure_init")
class AdventureInit(CustomAction):
    def run(self, context: Context, argv: CustomAction.RunArg) -> bool:
        _log(f"agent 代码版本：{AGENT_VERSION}")
        job = getattr(getattr(argv, "task_detail", None), "task_id", None)
        return _start_adventure(_as_dict(getattr(argv, "custom_action_param", None)), job=job)


def _select_answer(events, event, attrs, question):
    if STATE.policy is not None:
        return STATE.policy.choose(events, event, attrs, question, STATE.character,
                                   STATE.stage_seen, STATE.total_score())
    seq = None
    if _hook is not None:
        try:
            seq = _hook.observe(event, question) or None
        except Exception as exc:
            _log(f"本地扩展模块出错（{exc}），按阶段策略走")
    if logic.maybe_reset_exact_memo(STATE.character):
        _log(f"换角色（{STATE.character}），归纳表已重置")
    return logic.choose(events, event, attrs, question=question, answered=STATE.stage_seen, seq=seq)


def _event_question(events, event):
    if STATE.policy is not None:
        return logic.question_for_event(event, STATE.stage_seen, start=STATE.start_question,
                                        stage=events[event]["stage"], turns=STATE.policy.turns)
    logic.ensure_exact_index(events)
    return logic.question_for_event(event, STATE.stage_seen, start=STATE.start_question)


# --------------------------------------------------------------------------- #
# 读题 + 决策
# --------------------------------------------------------------------------- #
@AgentServer.custom_recognition("adventure_result")
class AdventureResult(CustomRecognition):
    """结算面板处理：先点「结束冒险」，再认「冒险成功 / 冒险失败」收工。

    `custom_recognition_param` 里的 `phase` 决定这一轮干哪件事：
    - `click`：认出「结束冒险」按钮 → 把它的框交给 pipeline 点掉
    - `check`：认出「冒险成功 / 冒险失败 / 直降为0」→ 记面板，由 pipeline 收工
    """

    def analyze(self, context: Context, argv: CustomRecognition.AnalyzeArg):
        try:
            checkpoint = getattr(STATE, "management_checkpoint", None)
            if checkpoint is not None and checkpoint.get("status") == "fatal":
                return None
            # binding 给的是 JSON 字符串（见 _as_dict 的说明），这层不解析的话
            # phase 会永远落到 "check"：结算节点该走 click 短路却变成 check，
            # 收工后每轮都 OCR 一次大 ROI 再判失败 → 第十题之后原地空转。
            param = _as_dict(getattr(argv, "custom_recognition_param", None))
            phase = (param.get("phase") or "check") if param else "check"

            # 大 ROI 的 OCR 很贵，每轮都跑会拖慢整局：唯一的闸门是
            # 「收尾后只剩点结束冒险」——click 阶段不用再跑 OCR，
            # 但必须返回「命中」把 pipeline 送到下一节点
            # 「结算确认」，由它执行 StopTask 正常收工。
            if STATE.finished and phase == "click":
                # 这里千万不能 return None：返回 None 只是「识别失败」，而「结算」
                # 是「答题循环」next 里的候选之一，候选失败不会触发它自己的
                # on_error（on_error 只对正式执行的节点生效），只会回头重试
                # 答题循环 → 整局原地空转不动（实测 02:12:11 收尾后 36 秒无响应）。
                # box 给左上角黑边，Click 点上去没有任何副作用。
                return CustomRecognition.AnalyzeResult(
                    box=(1, 1, 3, 3),
                    detail={"phase": "click", "skipped": True},
                )
            # 曾经这里还有一道「已记录答题数 < 9 就不跑 OCR」的闸门。
            # 它把「记录了几题」当成了「打到了第几题」：12-14 00:48 局第 8、
            # 9 题都没记上（第 8 题选项只读到 2 行，第 9 题画面已是结果面板），
            # done 停在 8，结算页出现时这里直接 return None、OCR 压根没跑
            # （maafw 日志「结算确认」只用了 4ms），顶部「冒险成功」认不出来；
            # 随后继续冒险模板在结算页「领取奖励」按钮上误命中，点出了领奖弹窗。
            # 结算页独有的文案不会出现在答题页/结果面板，每轮都跑不会误判。

            image = getattr(argv, "image", None)
            pairs = _texts_and_boxes(_ocr_detail(context, image, RESULT_NODE)) or []
            if not pairs:
                return None
            joined = " ".join(t.strip() for t, _ in pairs if t and t.strip())

            if phase == "click":
                if STATE.result_clicked:
                    return None
                for text, box in pairs:
                    if "结束冒险" in (text or "") and box:
                        STATE.result_clicked = True
                        _log(f"结算面板：点「{text.strip()}」")
                        return CustomRecognition.AnalyzeResult(
                            box=tuple(box),
                            detail={"phase": "click", "text": text[:20]},
                        )
                return None

            mark = _result_mark(joined)
            if not mark:
                return None
            _log_result(context, joined, mark)
            return CustomRecognition.AnalyzeResult(
                box=(0, 0, 1, 1),
                detail={"phase": "check", "mark": mark, "text": joined[:60]},
            )
        except Exception as exc:  # noqa: BLE001
            _log(f"结算识别异常，按未命中处理：{type(exc).__name__}: {exc}")
            return None


@AgentServer.custom_recognition("adventure_read")
class AdventureRead(CustomRecognition):
    def analyze(self, context: Context, argv: CustomRecognition.AnalyzeArg):
        # 任何异常都不该让整个任务崩掉：记录后按「未命中」处理（节点会走 on_error）
        try:
            return self._analyze(context, argv)
        except Exception as exc:  # noqa: BLE001
            _log(f"识别异常，按未命中处理：{type(exc).__name__}: {exc}")
            # 打出完整栈：只有异常消息时根本看不出是哪一行崩的
            import traceback

            for line in traceback.format_exc().rstrip().splitlines():
                _log("  " + line)
            return None

    def _analyze(self, context: Context, argv: CustomRecognition.AnalyzeArg):
        managed_checkpoint = getattr(STATE, 'management_checkpoint', None)
        if managed_checkpoint is not None and managed_checkpoint.get('status') == 'fatal':
            return None
        # 空转提示：游戏崩溃/断线回登录页时，这里会一轮轮空跑。
        # 只打一行日志方便定位，不改任何流程（是否退出仍由结算节点决定）。
        _now_ts = time.monotonic()
        if STATE.last_progress_ts and not STATE.idle_warned:
            _idle = _now_ts - STATE.last_progress_ts
            if _idle > 180:
                STATE.idle_warned = True
                _log(f"已经 {int(_idle)} 秒没有进展，可能已离开答题界面（游戏卡住/断线？）")
                managed_checkpoint = getattr(STATE, 'management_checkpoint', None)
                if managed_checkpoint is not None:
                    from script_task import write_status
                    write_status(managed_checkpoint, 'fatal', 'adventure_stalled',
                                 message='答题连续三分钟无进展，停止并保留当前局；不自动重启。')
                    return None

        image = getattr(argv, "image", None)
        # 点击行位置同样优先用运行时实测值，避免坐标偏移导致点错行
        boxes = _locate_options(image) or _ui()["layout"]["option_boxes"]

        # 优先用运行时实测的题干位置（应对分辨率/DPI/窗口差异），失败才用 pipeline 里的固定 ROI
        located = _locate_question(image)
        override = None
        if located:
            fixed = (_ui().get("layout") or {}).get("question_roi")
            roi = _union_roi(located, fixed) if fixed else located
            override = {QUESTION_NODE: {"recognition": {"type": "OCR", "param": {"roi": roi}}}}
            _log_once("question_located", f"题干定位：自适应={located}，取并集后={roi}")
        question = _ocr(context, image, QUESTION_NODE, override=override)
        if not question:
            _log("题干区域没有文字，判定为已离开答题界面")
            return None

        # 答完一题后会出现结果面板，此时题干仍在屏幕上，必须优先把它点掉
        if _is_result_panel(context, image):
            _log("检测到「继续冒险」按钮，判定为结果面板，点击它")
            STATE.last_progress_ts = time.monotonic()
            STATE.idle_warned = False
            # 这里不自己点：CONTINUE_BOX 的中心落在结算页「领取奖励」那一排，
            # 点下去就点到领取奖励上了。交给 pipeline 的「点红叉1/2」按固定
            # 坐标点右上角红叉。
            return None

        # 账本优先：点完选项后属性面板刷新比截图慢，读界面会拿到上一题的旧值，
        # 于是「明明够门槛却判成必然失败」——实测因此少算 5 分（魅力 6 被读成 4）。
        # 界面 OCR 只在账本为空（本局第一题）时兜底，那时刚进场、数值是静止的。
        if STATE.attrs:
            attrs = dict(STATE.attrs)
        else:
            attrs = _read_attrs(context, image) or {}
        STATE.attrs = dict(attrs)

        option_texts = _read_options(context, image)
        if not _looks_like_question(question, option_texts):
            _log(
                "不像答题界面（题干或选项不符），不做任何点击"
                f"｜题干：{question[:40]}｜选项：{option_texts}"
            )
            # 结算画面也走这条分支（「获得 N 积分」/「直降为0，冒险失败」）。
            # 认到就先点掉「结束冒险」，记收尾日志，然后返回 None 让 pipeline
            # 接着走「结算」→「结算确认」→ StopTask 正常收工。
            # 注意：**不能用 tasker.post_stop()** —— 从识别回调里停任务，pipeline
            # 会以 FAILED 结束，MFA 界面上就是「任务运行失败！」（实测 02:08:48）。
            mark = _result_mark(question)
            if mark or "结束冒险" in question:
                _click_end_adventure(context, image)
            if mark:
                _log_result(context, question, mark)
            return None

        event = _match_event(question) or _match_event_by_options(option_texts)
        if event:
            # 题号优先由「事件属于哪个阶段、在该阶段排第几个」反推：
            # 点击落不到新题上时同一题会被再答一次，用决策次数推题号会一路偏高，
            # 之后每一题的价值评估都偏后一个阶段（实测代价很大）。
            events = _events()
            if not STATE.stage_seen:
                # “继续冒险” on a daily card passes through initialization too.
                # Reuse this first readable question to handle a late/missing
                # progress bar on the transition frame.
                progress = _question_from_progress(image)
                stage = events[event].get("stage")
                if progress and logic.question_stage(progress) == stage:
                    if progress != STATE.start_question:
                        _log(f"继续冒险，从第 {progress + 1} 题开始。此前答题历史和积分未知。")
                    STATE.start_question = progress
            derived = _event_question(events, event)
            if derived is None:
                derived = STATE.question  # 题库元信息不全时的兜底
            STATE.question = derived + 1
            _key = (derived, event)
            if _key == STATE.clicked_key and STATE.answer_detail is not None:
                if STATE.repeat_count < _REPEAT_LIMIT:
                    STATE.repeat_count += 1
                    return None
                # 只补发上一次选择，绝不能用已经加过收益的账本再决策或累计属性。
                STATE.repeat_count = 0
                return self._click_answer(context, boxes, STATE.answer_detail)
            # 开局（第 1 题）：先用「角色」锁死初始六维，再拉表 ——
            # 初值对了，归纳表才只展开这一局真正会走到的状态，不做无用功。
            attrs = _opening_attrs(context, image, attrs, derived)
            if STATE.policy is not None:
                if not all(name in attrs for name in logic.ATTRS):
                    STATE.attrs = {}
                    STATE.char_checked = False
                    _log_once("rl_incomplete", "未读全六维属性，暂不选择，请保持属性面板可见。")
                    return None
                if not STATE.char_checked:
                    STATE.character = _read_character(context, image)
                    STATE.char_checked = True
                vector = logic.character_attrs(STATE.character) or (attrs if derived == 0 else {})
                STATE.character = next((name for name, values in logic.CHARACTERS.items() if values == vector), "")
                if not STATE.character:
                    _log_once("rl_no_role", "角色未能识别，强化学习仅使用已知六维和答题历史。")
            STATE.attrs = dict(attrs)
            if not STATE.initial_attrs:
                STATE.initial_attrs = dict(attrs)
            _t0 = time.perf_counter()
            decision = _select_answer(events, event, attrs, derived)
            _cost = time.perf_counter() - _t0
            STATE.table_cost = _cost
            STATE.attrs = _apply(attrs, decision.gains)
            if not STATE.strategy_logged:
                STATE.strategy_logged = True
                info = (f"推理 {_cost * 1000:.2f} ms" if STATE.policy is not None else
                        f"决策 {_cost:.2f} s，归纳表 {logic.exact_stats()[0]:,} 状态")
                _log(f"开局：角色={STATE.character or '未识别'}｜第 {derived + 1} 题={event}"
                     f"｜初值={' '.join(f'{k}{v}' for k, v in attrs.items())}")
                _log(f"本局策略：{_plan_label(decision)}（{info}）")
            _log(f"{decision.describe()}｜题干：{question}")
            # 本题得分：题库 `_meta.stages` 的固定值（成功 6/6/9/12/19，
            # 失败 3/3/4/6/9）。用题号索引的字典存，重复点击同一题不会重复计分。
            gained = logic.question_score(derived, decision.will_succeed)
            STATE.score_by_q[derived] = gained
            total = STATE.total_score()
            scope = "接管后累计" if STATE.start_question else "累计"
            # brief 是一行中文摘要：detail 的结构化字段在 maafw.log 里
            # 是一坨 JSON，加一行才好读（面板展示走 focus，不走这里）。
            detail = {
                "brief": (
                    f"第{derived + 1}题 {event} → 第{decision.index + 1}项「{decision.text}」"
                    f"（{'必定成功' if decision.will_succeed else '必然失败'}，"
                    f"+{gained} 分，{scope} {total} 分）"
                    f"｜{decision.reason}"
                ),
                "event": event,
                "question": derived + 1,
                "option": decision.index + 1,
                "text": decision.text,
                "will_succeed": decision.will_succeed,
                "gained": gained,
                "total": total,
                "gains": decision.gains,
                "reason": decision.reason,
                "options_ocr": option_texts,
            }
            _delta = "、".join(
                f"{k}{v:+d}" for k, v in (decision.gains or {}).items()
                if isinstance(v, int) and v
            )
            # 本地扩展钩子（如有）提供的额外一行，贴到面板上
            _order = ""
            if STATE.policy is None and _hook is not None:
                try:
                    _order = _hook.panel_text(derived)
                except Exception:             # noqa: BLE001
                    _order = ""
            _panel(
                f"**第 {derived + 1} 题** {event} → 第 {decision.index + 1} 项"
                f"「{decision.text}」\n\n"
                f"{'必定成功' if decision.will_succeed else '必然失败'}"
                f"　+{gained} 分　{scope} {total} 分\n\n"
                f"六维　{'　'.join(f'{k} {v}' for k, v in STATE.attrs.items())}"
                + (f"　（本题 {_delta}）" if _delta else "")
                + _order
            )
            STATE.answer_detail = detail
            STATE.clicked_key = _key
            STATE.repeat_count = 0
            STATE.last_progress_ts = time.monotonic()
            STATE.idle_warned = False
        else:
            _collect(question, attrs, option_texts, image)
            # 未知事件（通常是选项 OCR 截断或新事件）一律不点击：
            # 题库已覆盖 41 个事件，识别失败时乱点的代价（可能扣 9 点健康）远大于中断一次
            _log("未知事件：已记录题干与选项，但为安全起见不做任何点击")
            return None

        return self._click_answer(context, boxes, detail)

    @staticmethod
    def _click_answer(context, boxes, detail):
        box = boxes[detail["option"] - 1]
        # 先自己点一次，pipeline 的 Click 随后还会点一次：
        # 第 1 题（刚进答题界面）和转场后的那一题，游戏常把第一次点击吞掉，
        # 只点一次就会「跳过 8 次 → 重新决策 → 又贴一条面板」。
        try:
            _cx = int(box[0]) + int(box[2]) // 2
            _cy = int(box[1]) + int(box[3]) // 2
            _wait_stable(context)   # 动画停下再点
            context.tasker.controller.post_click(_cx, _cy).wait()
            finish_mouse_operation(context.tasker.controller)
        except Exception as _exc:            # noqa: BLE001
            _log(f"补点失败（{type(_exc).__name__}: {_exc}），交给 pipeline 点")
        # AnalyzeResult.detail 必须是 dict：binding 内部会自己 json.dumps
        # 见 source/binding/Python/maa/custom_recognition.py
        return CustomRecognition.AnalyzeResult(
            box=(int(box[0]), int(box[1]), int(box[2]), int(box[3])),
            detail=detail,
        )
