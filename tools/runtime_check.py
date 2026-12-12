"""检查仓库内的 Python 运行时是否完整可用。

脚本目录要能脱离系统 Python 独立运行，所以 `interface.json` 里的
`agent.child_exec` 指向 `runtimes/python/python.exe`。那个目录是本地
整理出来的（不入库、不进 git），一旦被误删或被清理工具扫掉，表现是
「MAA 启动后 agent 连不上」，日志里没有任何 Python 报错——很难查。

所以留一个自检入口：

    python tools/runtime_check.py

任何一项失败都会明确说明缺什么、怎么补。
"""
from __future__ import annotations

import argparse
import io
import json
import os
import subprocess
import sys
from pathlib import Path

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
PY_DIR = os.path.join(ROOT, "runtimes", "python")

# 内嵌 Python 必须包含的文件（原 update_engine/runtime.py，更新机制剥离后内联在这里）。
PYTHON_REQUIRED = (
    'python.exe', 'pythonw.exe', 'python3.dll', 'python312.dll', 'vcruntime140.dll', 'DLLs',
    'Lib/os.py', 'Lib/site-packages/maa/__init__.py', 'Lib/site-packages/numpy/__init__.py',
    'Lib/site-packages/strenum/__init__.py', 'Lib/site-packages/pynput/__init__.py',
    'Lib/site-packages/PIL/__init__.py', 'Lib/site-packages/PIL/_imaging.pyd',
    'Lib/site-packages/cv2/__init__.py', 'Lib/site-packages/cv2/cv2.pyd',
    'Lib/site-packages/six.py', 'Lib/site-packages/MaaAgentBinary', 'Lib/tkinter/__init__.py',
    'DLLs/_tkinter.pyd', 'DLLs/tcl86t.dll', 'DLLs/tk86t.dll',
    'tcl/tcl8.6/init.tcl', 'tcl/tk8.6/tk.tcl',
    'voyage-site/onnxruntime/__init__.py', 'voyage-site/scipy/__init__.py',
    'Lib/site-packages/winrt/windows/ui/notifications/__init__.py',
    'voyage-site/dxcam/__init__.py', 'voyage-site/comtypes/__init__.py',
    'Lib/site-packages/win32/win32api.pyd', 'Lib/site-packages/pywin32.pth',
    'Lib/site-packages/pywin32_system32/pywintypes312.dll',
)
REQUIRED = list(PYTHON_REQUIRED)

# 导入检查（在子进程里跑，避免污染本进程）
PROBE = (
    "import sys, numpy, strenum, tkinter, pynput, six, cv2, importlib.util\n"
    "from PIL import Image\n"
    "tkinter.Tcl()\n"
    "import site; from pathlib import Path\n"
    "site.addsitedir(str(Path(sys.executable).parent / 'voyage-site'))\n"
    "import dxcam, onnxruntime, win32api, win32process, win32gui; from scipy.ndimage import binary_dilation\n"
    "from maa.agent.agent_server import AgentServer\n"
    "from maa.toolkit import Toolkit\n"
    "from maa.custom_action import CustomAction\n"
    "from maa.custom_recognition import CustomRecognition\n"
    "from winrt.windows.ui.notifications import ToastNotificationManager\n"
    "from winrt.windows.data.xml.dom import XmlDocument\n"
    # Alchemy imports OpenCV lazily; importing jzld alone misses this dependency.
    "image = numpy.arange(25, dtype=numpy.float32).reshape(5, 5)\n"
    "assert float(cv2.matchTemplate(image, image, cv2.TM_CCOEFF_NORMED)[0, 0]) > .99\n"
    "assert numpy.isfinite(cv2.Sobel(image, cv2.CV_32F, 1, 0, ksize=3)).all()\n"
    """
import maa, PIL, scipy, comtypes, winrt.windows.ui.notifications
from maa.library import Library
runtime = Path(sys.argv[1]).resolve()
project = Path(sys.argv[2]).resolve()
if sys.version_info[:2] != (3, 12) or Path(sys.executable).resolve() != runtime / 'python.exe':
    raise RuntimeError('运行时必须来自候选目录的 CPython 3.12')
for module in (numpy, strenum, tkinter, pynput, six, cv2, PIL, maa, dxcam, onnxruntime, scipy,
               win32api, win32process, win32gui, comtypes, winrt.windows.ui.notifications):
    if not Path(module.__file__).resolve().is_relative_to(runtime):
        raise RuntimeError('模块来源不符 ' + module.__name__)
for native in (Library.framework_libpath, Library.agent_server_libpath):
    if not native or not Path(native).resolve().is_relative_to(runtime):
        raise RuntimeError('Maa 原生库来源不符')
voyage = project / 'agent/voyage'
spec = importlib.util.spec_from_file_location('runtime_model', voyage / 'zmxy4_treasure_hunt/voyage/core/onnx_model.py')
model = importlib.util.module_from_spec(spec)
spec.loader.exec_module(model)
detector = model.OnnxModel(str(voyage / 'weights/best.onnx'))
if not detector.forward(numpy.zeros((512, 800, 3), dtype=numpy.uint8)):
    raise RuntimeError('航海模型未返回检测类别')
sys.path.insert(0, str(project / 'agent'))
import adventure_policy, adventure_logic
actor = adventure_policy.load_policy()
decision = actor.choose(adventure_logic.load_events(), '冒险前没好武器',
                        adventure_logic.CHARACTERS['小玉'], 0, '小玉', {}, 0)
if decision.index != 1 or decision.plan != 'rl':
    raise RuntimeError('强化学习模型样例结果异常')
print('OK', sys.version.split()[0], numpy.__version__, 'OpenCV', cv2.__version__,
      'ONNX', onnxruntime.__version__, 'PPO', actor.steps)
"""
)


def _size(path: str) -> int:
    if os.path.isfile(path):
        return os.path.getsize(path)
    total = 0
    for base, _dirs, names in os.walk(path):
        for n in names:
            try:
                total += os.path.getsize(os.path.join(base, n))
            except OSError:
                pass
    return total


def _mb(n: int) -> str:
    return "%.1f MB" % (n / 1024 / 1024)


def required_path_exists(root, relative):
    """Accept both wheel naming conventions for the pinned CPython 3.12 x64 runtime."""
    path = Path(root) / relative
    candidates = [path]
    if relative == 'Lib/site-packages/PIL/_imaging.pyd':
        candidates.append(path.with_name('_imaging.cp312-win_amd64.pyd'))
    elif relative == 'Lib/site-packages/cv2/cv2.pyd':
        candidates.extend(path.with_name(name) for name in ('cv2.abi3.pyd', 'cv2.cp312-win_amd64.pyd'))
    is_directory = relative in ('DLLs', 'Lib/site-packages/MaaAgentBinary')
    return any(not item.is_symlink() and (item.is_dir() if is_directory else item.is_file())
               for item in candidates)


def check_files(runtime=None) -> list:
    return [relative for relative in REQUIRED if not required_path_exists(runtime or PY_DIR, relative)]


def check_probe(runtime=None) -> tuple:
    """返回 (ok, 说明)。"""
    directory = Path(runtime or PY_DIR).resolve()
    exe = directory / "python.exe"
    env = dict(os.environ)
    env.pop("MAAFW_BINARY_PATH", None)
    try:
        r = subprocess.run(
            [str(exe), "-B", "-E", "-s", "-P", "-X", "utf8", "-c", PROBE, str(directory), ROOT],
            cwd=directory, env=env,
            capture_output=True, text=True, encoding="utf-8", errors="replace",
            timeout=120,
        )
    except FileNotFoundError:
        return False, "解释器不存在：%s" % exe
    except subprocess.TimeoutExpired:
        return False, "导入检查超时（>120s）"
    if r.returncode != 0:
        tail = (r.stderr or r.stdout or "").strip().splitlines()
        return False, (tail[-1] if tail else "退出码 %d" % r.returncode)
    return True, r.stdout.strip()


def check_interface() -> tuple:
    """interface.json 的 child_exec 是否指向本仓库的解释器。"""
    want = "./runtimes/python/python.exe"
    results = []
    for p in (os.path.join(ROOT, "assets", "interface.json"),
              os.path.join(ROOT, "interface.json")):
        if not os.path.exists(p):
            continue
        try:
            with io.open(p, encoding="utf-8") as f:
                d = json.load(f)
        except Exception as exc:  # noqa: BLE001
            results.append((os.path.basename(p), "无法解析：%s" % exc))
            continue
        got = (d.get("agent") or {}).get("child_exec")
        args = (d.get("agent") or {}).get("child_args") or []
        if got != want:
            results.append((p, "child_exec 是 %r，应为 %r" % (got, want)))
        elif not ("-E" in args and "-s" in args):
            results.append((p, "child_args 缺 -E -s（会被系统用户级 site-packages 污染）：%r" % (args,)))
    return results


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--runtime", type=Path, default=Path(PY_DIR), help="指定待自检的 Python 目录")
    runtime = parser.parse_args().runtime.resolve()
    print("仓库根：", ROOT)
    print("运行时：", runtime)
    if not os.path.isdir(runtime):
        print("\n[失败] runtimes/python 不存在。")
        print("  这是本地整理出来的运行时，不在 git 里。重建方法见 docs/zh_cn/生存大冒险-使用说明.md。")
        return 1
    print("体积：  ", _mb(_size(runtime)))
    print()

    ok = True

    missing = check_files(runtime)
    if missing:
        ok = False
        print("[失败] 缺少以下条目：")
        for m in missing:
            print("   -", m)
    else:
        print("[通过] 必需文件齐全")

    good, msg = check_probe(runtime)
    if good:
        print("[通过] 导入检查：", msg)
    else:
        ok = False
        print("[失败] 导入检查：", msg)

    problems = check_interface()
    if problems:
        ok = False
        for name, why in problems:
            print("[失败] interface 配置：", name)
            print("       ", why)
    else:
        print("[通过] interface.json 的 child_exec / child_args 正确")

    print()
    print("结论：", "全部通过" if ok else "有问题，见上面")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
