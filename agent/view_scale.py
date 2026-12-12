"""全局截图缩放：把所有任务的截图统一到短边 720（约 1147x720）。

项目里所有 pipeline 的 roi 都是按 1147x720 写的。只要截图尺寸一致，识别
就一致；尺寸变了（造梦盒子默认窗口是 940x590）roi 就全部错位。

MAA 的 Controller 自带缩放，而且默认是开的。项目里的 `_grab` 曾经把它关成
`set_screenshot_use_raw_size(True)`，才导致换台机器就认不出东西。

这里提供 `ensure_view_scale()`：把控制器设成「吃缩放、短边 720」。
任务入口直接调它；sink 只是兜底。
"""

from __future__ import annotations

import logging
import threading

logger = logging.getLogger(__name__)

# 截图短边缩放到多少像素。造梦盒子客户区比例固定 1.593，
# 短边 720 -> 长边必然是 1147，正好是本项目 roi 的基准尺寸。
SHORT_SIDE = 720

# Tasker.controller 会反复构造包装对象。连接由原生句柄标识，连接事件使旧状态失效。
_DONE = set()
_PENDING = {}
_LOCK = threading.Lock()


def _identity(controller):
    handle = getattr(controller, "_handle", None)
    handle = getattr(handle, "value", handle)
    if isinstance(handle, int) and handle:
        return handle
    # 模拟控制器没有原生句柄，在对象上保存标识以防 Python 复用对象地址。
    token = getattr(controller, "_scale_token", None)
    if token is None:
        token = object()
        setattr(controller, "_scale_token", token)
    return token


def ensure_view_scale(controller, quiet: bool = True, *, frame=None) -> bool:
    """每次连接只初始化一次。炼丹临时切换原图由调用方在 finally 中恢复。"""
    if controller is None:
        return False
    key = _identity(controller)
    with _LOCK:
        if key in _DONE:
            return True
        if key in _PENDING:
            # IPC 可能同步触发控制器回调。不可持锁调用原生接口或等待自己的回调。
            return False
        # 初始帧已经满足宿主的短边配置时，重复 SetOption 会把原生目标尺寸清零，
        # 让第一次触摸在内部额外截一帧。这里只接受未发生移动的当前帧。
        if frame is not None and min(frame.shape[:2]) == SHORT_SIDE:
            _DONE.add(key)
            return True
        _PENDING[key] = owner = object()
    ok = False
    try:
        if controller.set_screenshot_use_raw_size(False) is False:
            return False
        ok = controller.set_screenshot_target_short_side(SHORT_SIDE) is not False
        return ok
    except Exception as error:
        if not quiet:
            logger.warning("设置截图缩放失败：%s", error)
        return False
    finally:
        with _LOCK:
            if _PENDING.get(key) is owner:
                _PENDING.pop(key)
                if ok:
                    _DONE.add(key)


def _controller_event(controller, phase, action):
    if action == "connect":
        if phase in ("Starting", "Failed"):
            with _LOCK:
                key = _identity(controller)
                _DONE.discard(key)
                _PENDING.pop(key, None)
            return
        if phase != "Succeeded":
            return
    elif phase != "Starting":
        return
    ensure_view_scale(controller)


def _create_sink():
    from maa.controller import ControllerEventSink

    class _ViewScaleSink(ControllerEventSink):
        def on_controller_action(self, controller, noti_type, detail):
            _controller_event(controller, noti_type.name, detail.action)

    return _ViewScaleSink()


def install_sink() -> None:
    """连接时重设，已连接后才挂载 Agent 的场景在首次动作兜底。"""
    try:
        from maa.agent.agent_server import AgentServer
        AgentServer.add_controller_sink(_create_sink())
    except Exception as error:
        logger.warning("注册截图缩放 sink 失败：%s", error)
