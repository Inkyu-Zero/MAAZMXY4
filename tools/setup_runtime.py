"""把系统 Python 里的解释器与依赖整理进仓库的 runtimes/python/。

为什么要这么干：脚本要脱离系统 Python 独立运行，`interface.json` 的
`agent.child_exec` 指向 `runtimes/python/python.exe`。那份运行时是本地
整理出来的（不进 git），一旦被清理工具扫掉，表现是「MAA 启动后 agent
连不上」，日志里连 Python 报错都没有。

本机正常情况下不需要跑这个脚本。只有在 runtimes/python 丢了、或者换了
一台电脑时才需要执行一次：

    python tools/setup_runtime.py          # 从本机 Python 3.12 重建
    python tools/setup_runtime.py --check  # 只做自检

依赖的系统 Python 上必须有 maafw / numpy / strenum / pynput / Pillow / OpenCV。
缺的话先装：  py -3.12 -m pip install maafw numpy strenum pynput Pillow opencv-python
"""
from __future__ import annotations

import argparse
import os
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path
from uuid import uuid4

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
PY_DIR = os.path.join(ROOT, "runtimes", "python")

# 解释器本体
TOP_FILES = [
    "python.exe", "python3.dll", "python312.dll", "pythonw.exe",
    "vcruntime140.dll", "vcruntime140_1.dll",
]

# 不裁剪 tkinter（agent 侧可能用到）；只跳过测试、文档和开发工具。
LIB_EXCLUDE = {
    "site-packages", "__pycache__", "test", "tests", "idlelib",
    "turtledemo", "ensurepip", "venv", "pydoc_data", "lib2to3", "distutils",
}

# 必须一起带走的第三方包（maa 的运行时依赖）
SITE_PACKAGES = [
    "maa", "MaaAgentBinary", "numpy", "numpy.libs", "strenum", "pynput", "PIL", "pillow.libs", "cv2",
]
SITE_FILES = ["typing_extensions.py", "six.py"]


def find_system_python() -> str | None:
    """返回系统 Python 3.12 的安装目录（sys.prefix）。"""
    probes = [
        ["py", "-3.12", "-c", "import sys; print(sys.prefix) if sys.version_info[:2] == (3, 12) else sys.exit(1)"],
        ["python", "-c", "import sys; print(sys.prefix) if sys.version_info[:2] == (3, 12) else sys.exit(1)"],
        ["python3", "-c", "import sys; print(sys.prefix) if sys.version_info[:2] == (3, 12) else sys.exit(1)"],
    ]
    for cmd in probes:
        try:
            r = subprocess.run(cmd, capture_output=True, text=True,
                               encoding="utf-8", errors="replace", timeout=60)
        except (FileNotFoundError, subprocess.TimeoutExpired):
            continue
        if r.returncode == 0:
            prefix = (r.stdout or "").strip().splitlines()
            if prefix and os.path.isdir(prefix[-1]):
                return prefix[-1]
    return None


def has_maa(prefix: str) -> bool:
    r = subprocess.run(
        [os.path.join(prefix, "python.exe"), "-B", "-E", "-s", "-P", "-c",
         "import maa, numpy, strenum, cv2; from PIL import Image; print('ok')"],
        capture_output=True, text=True, encoding="utf-8", errors="replace",
        timeout=120,
    )
    return r.returncode == 0


def copy_tree(src: str, dst: str, skip: set | None = None) -> int:
    """复制目录，返回复制的文件数。"""
    n = 0
    skip = skip or set()
    for base, dirs, files in os.walk(src):
        dirs[:] = [d for d in dirs if d not in skip and d != "__pycache__"]
        rel = os.path.relpath(base, src)
        target = dst if rel == "." else os.path.join(dst, rel)
        os.makedirs(target, exist_ok=True)
        for f in files:
            if f.endswith((".pyc", ".pyo")):
                continue
            shutil.copy2(os.path.join(base, f), os.path.join(target, f))
            n += 1
    return n


def build(prefix: str, destination=None) -> int:
    """Populate a new directory only. Never clear an existing environment."""
    destination = os.fspath(destination or PY_DIR)
    os.makedirs(destination, exist_ok=False)
    os.makedirs(os.path.join(destination, "Lib", "site-packages"))

    print("1) 解释器本体")
    for f in TOP_FILES:
        src = os.path.join(prefix, f)
        if os.path.exists(src):
            shutil.copy2(src, os.path.join(destination, f))
            print("   +", f)

    print("2) DLLs")
    n = copy_tree(os.path.join(prefix, "DLLs"), os.path.join(destination, "DLLs"))
    print("   %d 个文件" % n)
    # 保留 Tcl/Tk，维持已有 Python 组件的运行时兼容性。
    n = copy_tree(os.path.join(prefix, "tcl"), os.path.join(destination, "tcl"))
    print("   Tcl/Tk: %d 个文件" % n)

    print("3) 标准库（跳过 %s）" % "、".join(sorted(LIB_EXCLUDE)))
    n = copy_tree(os.path.join(prefix, "Lib"), os.path.join(destination, "Lib"), LIB_EXCLUDE)
    print("   %d 个文件" % n)

    print("4) 第三方包")
    sp_src = os.path.join(prefix, "Lib", "site-packages")
    sp_dst = os.path.join(destination, "Lib", "site-packages")
    for pkg in SITE_PACKAGES:
        src = os.path.join(sp_src, pkg)
        if os.path.isdir(src):
            n = copy_tree(src, os.path.join(sp_dst, pkg))
            print("   + %-18s %d 个文件" % (pkg, n))
        else:
            print("   ! %s 不存在（系统 Python 里没装？）" % pkg)
    for f in SITE_FILES:
        src = os.path.join(sp_src, f)
        if os.path.exists(src):
            shutil.copy2(src, os.path.join(sp_dst, f))
            print("   +", f)
    # dist-info 保留版本信息
    for name in os.listdir(sp_src):
        if name.endswith(".dist-info") and any(
            name.lower().startswith(p.lower() + "-")
            for p in ("maafw", "MaaAgentBinary", "numpy", "strenum", "pynput", "six", "pillow", "opencv_python", "opencv_python_headless")
        ):
            copy_tree(os.path.join(sp_src, name), os.path.join(sp_dst, name))
            print("   +", name)
    return 0


def install_dependencies(prefix, destination):
    for requirements, target in (
        ("windows-requirements.txt", destination / "Lib" / "site-packages"),
        ("voyage-requirements.txt", destination / "voyage-site"),
    ):
        subprocess.run([
            os.path.join(prefix, "python.exe"), "-B", "-E", "-s", "-m", "pip", "install", "--only-binary=:all:",
            "--no-deps", "--no-compile", "--upgrade", "--target", str(target),
            "-r", os.path.join(ROOT, "tools", requirements),
        ], check=True)


def verify_candidate(path):
    subprocess.run([sys.executable, "-B", os.path.join(ROOT, "tools", "runtime_check.py"),
                    "--runtime", str(path)], check=True)


def _identity(path):
    if not os.path.lexists(path):
        return None
    if path.is_symlink() or (hasattr(path, "is_junction") and path.is_junction()) or not path.is_dir():
        raise ValueError("运行时目录为链接或非目录，请先核对路径。")
    stat = path.stat()
    return stat.st_dev, stat.st_ino, stat.st_mtime_ns


def rebuild(prefix, target=None):
    """Build on the target volume. Keep the original as a rollback directory."""
    target = Path(target or PY_DIR).absolute()
    parent = target.parent
    parent.mkdir(parents=True, exist_ok=True)
    if parent.resolve() != parent or target.name in ("", ".", ".."):
        raise ValueError("运行时父目录必须是确定的普通路径。")
    previous = _identity(target)
    backup = parent / (".python-rollback-" + uuid4().hex) if previous else None
    with tempfile.TemporaryDirectory(dir=parent, prefix=".python-build-") as temporary:
        candidate = Path(temporary) / "python"
        build(prefix, candidate)
        install_dependencies(prefix, candidate)
        verify_candidate(candidate)
        if _identity(target) != previous or _identity(candidate) is None:
            raise ValueError("构建期间运行时目录已变化，未切换。")
        if backup:
            target.rename(backup)
        try:
            candidate.rename(target)
        except BaseException:
            if backup:
                if os.path.lexists(target):
                    raise RuntimeError(f"目标已被占用，原运行时保留在 {backup}。")
                try:
                    backup.rename(target)
                except OSError as exc:
                    raise RuntimeError(f"无法还原目录，请从 {backup} 恢复原运行时。") from exc
            raise
    return backup


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--check", action="store_true", help="只做自检，不重建")
    args = ap.parse_args()

    if args.check:
        return subprocess.call([sys.executable, os.path.join(ROOT, "tools", "runtime_check.py")])

    prefix = find_system_python()
    if not prefix:
        print("找不到系统 Python 3.12。请先安装，或手工把 Python 目录放到 runtimes/python。")
        return 1
    print("系统 Python：", prefix)
    if not has_maa(prefix):
        print("这个 Python 里 import maa / numpy / strenum / PIL / cv2 失败。")
        print("请先执行：  py -3.12 -m pip install maafw numpy strenum pynput Pillow opencv-python")
        return 1

    try:
        backup = rebuild(prefix)
    except (OSError, ValueError, RuntimeError, subprocess.SubprocessError) as exc:
        print("运行时重建未完成：", exc)
        return 1
    print("候选运行时已通过自检，已切换到", PY_DIR)
    if backup:
        print("原运行时备份：", backup)
    return 0


if __name__ == "__main__":
    sys.exit(main())
