"""Keep AIR's synthetic hover stable while one owned input operation runs."""
from contextlib import contextmanager
import ctypes
from ctypes import wintypes
from pathlib import Path
import threading
import time

_library = None
_library_lock = threading.Lock()
# 2026-12-24 19:29 单轮回放前，AIR 线程因窗口重排约 1 秒未处理消息，
# 1 秒握手恰好超时（Windows 1460），输入尚未发送。Begin 超时会自行撤销
# 钩子与租约，因此只在明确超时时重新握手；总等待约 3.75 秒，仍保持有界。
_BEGIN_TIMEOUT = 1460
_BEGIN_ATTEMPTS = 4
_BEGIN_RETRY_DELAY = 0.25


class MouseGuardError(RuntimeError):
    """Cleanup cannot be confirmed; do not retry it by restarting the game."""


def _native():
    global _library
    with _library_lock:
        if _library is None:
            path = Path(__file__).resolve().parents[1]/'runtimes/win-x64/native/MaaBackgroundMouseGuard.dll'
            if not path.is_file():
                raise RuntimeError('缺少后台鼠标保护模块，请更新完整的小助手运行文件。')
            lib = ctypes.WinDLL(str(path), use_last_error=True)
            lib.MaaMouseGuardVersion.restype = ctypes.c_uint
            if lib.MaaMouseGuardVersion() != 1:
                raise RuntimeError('后台鼠标保护模块版本不兼容。')
            lib.MaaMouseGuardBegin.argtypes = [wintypes.HWND]
            lib.MaaMouseGuardBegin.restype = ctypes.c_void_p
            lib.MaaMouseGuardEnd.argtypes = [ctypes.c_void_p, ctypes.POINTER(wintypes.DWORD)]
            lib.MaaMouseGuardEnd.restype = wintypes.BOOL
            _library = lib
        return _library


def _air_window(hwnd):
    api = ctypes.WinDLL('user32', use_last_error=True)
    api.GetClassNameW.argtypes = [wintypes.HWND, wintypes.LPWSTR, ctypes.c_int]
    name = ctypes.create_unicode_buffer(128)
    if not api.GetClassNameW(hwnd, name, len(name)):
        raise RuntimeError('绑定窗口已关闭，未发送鼠标输入。')
    return name.value == 'ApolloRuntimeContentWindow'


@contextmanager
def hold_background_mouse(controller=None, *, hwnd=None):
    """No screenshots, cursor/window movement, or keyboard interception.

    Non-Win32 and non-AIR controllers retain their original behavior. Native
    begin pins the target process and excludes simultaneous leases. End runs
    even when an action fails or cancellation is raised. Only a timed-out
    begin handshake is retried; no input has been sent at that point.
    """
    if hwnd is None:
        info = getattr(controller, 'info', None)
        if info is None or isinstance(info, dict) and 'hwnd' not in info:
            yield
            return
        from mouse_input import bound_hwnd
        hwnd = bound_hwnd(controller)
    if not hwnd or not _air_window(hwnd):
        yield
        return
    lib = _native()
    session = None
    for attempt in range(_BEGIN_ATTEMPTS):
        session = lib.MaaMouseGuardBegin(hwnd)
        if session:
            break
        code = ctypes.get_last_error()
        if code != _BEGIN_TIMEOUT or attempt + 1 >= _BEGIN_ATTEMPTS:
            break
        time.sleep(_BEGIN_RETRY_DELAY)
    if not session:
        raise RuntimeError(f'无法启用目标窗口的后台鼠标保护（Windows {code}），未发送输入。')
    try:
        yield
    finally:
        filtered = wintypes.DWORD()
        try:
            cleaned = lib.MaaMouseGuardEnd(session, ctypes.byref(filtered))
            code = ctypes.get_last_error() if not cleaned else 0
        except Exception as error:
            raise MouseGuardError('后台鼠标保护清理异常，已停止任务，不自动重启：' + str(error)) from error
        if not cleaned:
            raise MouseGuardError(f'后台鼠标保护清理未确认（Windows {code}），已停止任务，不自动重启。')
