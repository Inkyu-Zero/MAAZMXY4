# -*- coding: utf-8 -*-
"""识别失败的第一诊断入口：只读日志，不猜。

用法：
    runtimes/python/python.exe tools/diag_recognize.py 迷宫寻宝_点图标

它会打印最近一次该节点的识别参数与结果，并在存在 click_frame.png 时
用同一模板在 MFA 真帧上重跑一遍，给出真实分数与位置。

为什么必须先跑这个：
    MAA 的 box 是 1147x720 帧坐标；自己 PrintWindow 截的是 1410x885。
    不缩放就比，位置永远对不上，会把「时机问题」误判成「模板问题」。
"""
import io
import json
import os
import re
import sys

_HERE = os.path.dirname(os.path.abspath(__file__))
_ROOT = os.path.dirname(_HERE)
_LOG = os.path.join(_ROOT, "debug", "maafw.log")
_FRAME = os.path.join(_ROOT, "debug", "maze", "click_frame.png")


def _read_tail(path, limit=400000):
    with io.open(path, encoding="utf-8", errors="ignore") as f:
        f.seek(0, os.SEEK_END)
        size = f.tell()
        f.seek(max(0, size - limit))
        return f.read().splitlines()


def _raw_json_after(text, key):
    """从 'key=[{...}]' 里切出完整的 JSON 数组，允许后面还有别的字段。"""
    i = text.find(key)
    if i < 0:
        return None
    seg = text[i + len(key):]
    dec = json.JSONDecoder()
    try:
        value, _ = dec.raw_decode(seg)
        return value
    except Exception:
        return None


def main():
    if len(sys.argv) < 2:
        print(__doc__)
        return 2
    node = sys.argv[1]
    if not os.path.isfile(_LOG):
        print("没有日志：%s" % _LOG)
        return 2

    lines = [l for l in _read_tail(_LOG)
             if node in l and ("Matcher::analyze" in l or "OCRer::analyze" in l)]
    if not lines:
        print("日志里没有 %s 的识别记录（节点名写对了吗？任务跑过吗？）" % node)
        return 1

    last = lines[-1]
    print("=" * 78)
    print("最近一次识别：%s" % last[:23])
    kind = "TemplateMatch" if "Matcher::analyze" in last else "OCR"
    print("算法：%s" % kind)

    all_results = _raw_json_after(last, "all_results_=")
    if all_results is not None:
        print("候选 %d 条：" % len(all_results))
        for it in all_results[:8]:
            print("   %-12s score=%.4f  box=%s" % (it.get("text", ""), it.get("score", 0), it.get("box")))
    if "filtered_results_=" in last:
        filt = _raw_json_after(last, "filtered_results_=")
        print("过阈值后：%d 条" % (len(filt) if filt is not None else -1))

    for key in ("param_.template_=", "param_.thresholds=", "param_.method=",
                "param_.green_mask=", "param_.roi="):
        i = last.find(key)
        if i >= 0:
            tail = last[i + len(key):]
            end = min([x for x in (tail.find("] ["), tail.find(" ["), len(tail)) if x >= 0])
            print("%-22s %s" % (key.rstrip("="), tail[:end].strip()))

    # 有 MFA 真帧就复算一遍
    if kind == "TemplateMatch" and os.path.isfile(_FRAME):
        import numpy as np
        import cv2
        frame = cv2.imdecode(np.fromfile(_FRAME, dtype=np.uint8), cv2.IMREAD_COLOR)
        print("\nMFA 真帧：%s  %s" % (frame.shape, _FRAME))
        name = None
        i = last.find("param_.template_=")
        if i >= 0:
            name = re.findall(r'"([^"]+\.png)"', last[i:])
        if name:
            rel = name[0]
            for base in ("resource/base/image", "assets/resource/base/image"):
                p = os.path.join(_ROOT, base.replace("/", os.sep), rel.replace("/", os.sep))
                if os.path.isfile(p):
                    tpl = cv2.imdecode(np.fromfile(p, dtype=np.uint8), cv2.IMREAD_COLOR)
                    roi = frame[90:590, 290:950]
                    res = cv2.matchTemplate(roi, tpl, cv2.TM_CCOEFF_NORMED)
                    res = np.nan_to_num(res, nan=0, posinf=0, neginf=0)
                    _, mx, _, loc = cv2.minMaxLoc(res)
                    print("复算：模板 %s  best=%.4f @ (%d,%d)"
                          % (rel, mx, loc[0] + 290, loc[1] + 90))
                    print("（若这里的分数和日志里的不一致，说明帧不是同一张，先解决帧的问题）")
                    break
            else:
                print("找不到模板文件 %s" % rel)
    else:
        print("\n没有 click_frame.png。让任务的点图标动作跑一次，它会存下 MFA 真帧。")
    print("=" * 78)
    return 0


if __name__ == "__main__":
    sys.exit(main())
