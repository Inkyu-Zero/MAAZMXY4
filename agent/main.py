import os
import sys

# ⚠️ 必须在 import maa 之前设置：maa 包默认从 site-packages/maa/bin 加载原生 DLL，
# 为了不把那份 59 MB 的副本打两遍，已把它挪到 runtimes/win-x64/native。
# 目录不存在时（比如源码直跑）保持默认行为，不动环境变量。
_HERE = os.path.dirname(os.path.abspath(__file__))
_NATIVE = os.path.join(os.path.dirname(_HERE), "runtimes", "win-x64", "native")
if os.path.isdir(_NATIVE):
    os.environ.setdefault("MAAFW_BINARY_PATH", _NATIVE)

from maa.agent.agent_server import AgentServer
from maa.toolkit import Toolkit

import adventure
import battle_player
import battle_ui
import game_management_login
import loop_counter
import script_task

AgentServer.custom_recognition('battle_no_revive')(battle_ui.NoRevivePrompt)

# 可选任务扩展：模块存在就注册，缺失则静默跳过，不影响其它任务。
try:
    import adventure_drops_action  # noqa: F401
except Exception:  # noqa: BLE001
    pass

try:
    import jzld_action  # noqa: F401
except Exception:  # noqa: BLE001
    pass

try:
    import cursor_action  # noqa: F401
except Exception:  # noqa: BLE001
    pass

try:
    import voyage_action  # noqa: F401
except Exception:  # noqa: BLE001
    pass

try:
    import fuguo_action  # noqa: F401
except Exception:  # noqa: BLE001
    pass


try:
    # 依赖 fuguo_action 的 _find_hwnd / _tap，必须排在它后面
    import maze_action  # noqa: F401
except Exception:  # noqa: BLE001
    pass

try:
    import view_scale
except Exception:  # noqa: BLE001
    view_scale = None

try:
    import dev_reload
except Exception:  # noqa: BLE001
    dev_reload = None


def main():
    Toolkit.init_option("./")

    if len(sys.argv) < 2:
        print("Usage: python main.py <socket_id>")
        print("socket_id is provided by AgentIdentifier.")
        sys.exit(1)
        
    socket_id = sys.argv[-1]

    # 每次控制器连接设一次短边 720，已连接的控制器在首个动作兜底。
    # 各任务入口还会主动调一次 ensure_view_scale，sink 只是保险。
    # 不装 controller sink：MFA 停止任务时会先发 tasker_stopping，sink
    # 在那个时点还会对 controller 调 set_screenshot_target_short_side，
    # 而 MAA 内部正在切 controller 状态 —— 12-01 00:14:26 那次闪退就是
    # 先 handle_tasker_stopping 再连着两条 MaaControllerSetOption
    # (key=3 / key=2) 之后断掉的。每个任务入口自己会调 ensure_view_scale，
    # 九转炼丹的 finally 也会调，不需要 sink 兜底。

    # 开发期热重载（MAA_DEV_RELOAD=1 才开）：改 agent/*.py 自动断开重连，
    # 不用重启 MFA。默认关闭，不影响正常使用。
    if dev_reload is not None:
        dev_reload.start(socket_id)

    AgentServer.start_up(socket_id)
    AgentServer.join()
    AgentServer.shut_down()


if __name__ == "__main__":
    main()
