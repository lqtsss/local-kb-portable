#!/usr/bin/env python3
"""本地 AI 工作台 · 桌面待办 / 日程挂件窗口工具（位置 / 透明度 / 置顶 / pywebview 桥）。

界面是 web/widget.html（由 app.py 或主窗口开关创建窗口），数据走 /api/todos，
落盘 <项目根>/data/todos.json —— 主窗口的「待办 · 日程」页、悬浮挂件共用这一份数据。
"""

from __future__ import annotations

import json
import os
import subprocess
import sys
import threading
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parent
PORT = int(os.environ.get("KB_WEB_PORT", "8899"))
BASE = f"http://127.0.0.1:{PORT}"
STATE_FILE = Path(
    os.environ.get("TODO_STATE_FILE") or (ROOT / "data" / "widget_state.json")
)

W, H_OPEN, H_FOLD = 620, 640, 50


_OPENER = urllib.request.build_opener(urllib.request.ProxyHandler({}))


def api_ok(timeout=2.0) -> bool:
    try:
        with _OPENER.open(BASE + "/api/ping", timeout=timeout) as r:
            return r.status == 200
    except Exception:  # noqa: BLE001
        return False


def load_state() -> dict:
    try:
        return json.loads(STATE_FILE.read_text(encoding="utf-8"))
    except Exception:  # noqa: BLE001
        return {}


def save_state(st: dict) -> None:
    try:
        STATE_FILE.parent.mkdir(parents=True, exist_ok=True)
        STATE_FILE.write_text(json.dumps(st, ensure_ascii=False), encoding="utf-8")
    except Exception:  # noqa: BLE001
        pass


def screen_size():
    """真实可见桌面尺寸（用 Tk 问，和窗口坐标同一套刻度）。"""
    try:
        import tkinter as tk

        r = tk.Tk()
        r.withdraw()
        sw, sh = r.winfo_screenwidth(), r.winfo_screenheight()
        r.destroy()
        return int(sw), int(sh)
    except Exception:  # noqa: BLE001
        import ctypes

        return ctypes.windll.user32.GetSystemMetrics(0), ctypes.windll.user32.GetSystemMetrics(1)


def place_window(win, x=None, y=None, margin=24):
    """把窗口钉到屏幕右下角（或 saved 位置），夹在屏幕里面。"""
    import ctypes
    from ctypes import wintypes

    u = ctypes.windll.user32
    sw, sh = screen_size()
    hwnd = u.FindWindowW(None, "待办 · 日程")
    if not hwnd:
        return x, y
    rect = wintypes.RECT()
    u.GetWindowRect(hwnd, ctypes.byref(rect))
    rw, rh = rect.right - rect.left, rect.bottom - rect.top
    if x is None or y is None:
        x, y = sw - rw - margin, sh - rh - margin
    x = max(margin, min(int(x), sw - rw - margin))
    y = max(margin, min(int(y), sh - rh - margin))
    # SWP_NOSIZE | SWP_NOZORDER，只挪位置
    u.SetWindowPos(hwnd, 0, x, y, 0, 0, 0x0001 | 0x0004)
    # 再校一次，防止 DPI 换算差几像素露边
    u.GetWindowRect(hwnd, ctypes.byref(rect))
    dx = max(0, rect.right - (sw - 4)) + min(0, rect.left - margin)
    dy = max(0, rect.bottom - (sh - 4)) + min(0, rect.top - margin)
    if dx or dy:
        u.SetWindowPos(hwnd, 0, rect.left - dx, rect.top - dy, 0, 0, 0x0001 | 0x0004)
        x, y = rect.left - dx, rect.top - dy
    return x, y


GWL_EXSTYLE = -20
WS_EX_LAYERED = 0x00080000
LWA_ALPHA = 0x00000002
HWND_TOPMOST = -1
HWND_NOTOPMOST = -2
SWP_NOMOVE = 0x0002
SWP_NOSIZE = 0x0001
SWP_NOACTIVATE = 0x0010


def _hwnd(title="待办 · 日程"):
    import ctypes

    return ctypes.windll.user32.FindWindowW(None, title)


def apply_alpha(percent):
    """整窗半透明（分层窗口 alpha），40 以下太糊，这里夹到 30~100。"""
    import ctypes

    a = max(30, min(100, int(percent or 100)))
    hwnd = _hwnd()
    if not hwnd:
        return a
    u = ctypes.windll.user32
    ex = u.GetWindowLongW(hwnd, GWL_EXSTYLE)
    u.SetWindowLongW(hwnd, GWL_EXSTYLE, ex | WS_EX_LAYERED)
    u.SetLayeredWindowAttributes(hwnd, 0, int(a * 255 / 100), LWA_ALPHA)
    return a


def apply_topmost(flag):
    import ctypes

    hwnd = _hwnd()
    if hwnd:
        ctypes.windll.user32.SetWindowPos(
            hwnd, HWND_TOPMOST if flag else HWND_NOTOPMOST, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE,
        )
    return bool(flag)


class Api:
    """JS 侧 window.pywebview.api 的桥。"""

    def __init__(self, state: dict):
        self._state = state
        self._win = None

    def bind(self, win):
        self._win = win

    def close(self):
        if self._win:
            self._win.destroy()

    def resize(self, w, h):
        if self._win:
            self._win.resize(int(w), int(h))

    def move(self, x, y):
        if self._win:
            self._win.move(int(x), int(y))

    def remember(self, x, y):
        self._state["x"], self._state["y"] = int(x), int(y)
        save_state(self._state)

    def set_alpha(self, percent):
        self._state["alpha"] = apply_alpha(percent)
        save_state(self._state)
        return self._state["alpha"]

    def set_topmost(self, flag):
        flag = bool(flag)
        if self._win is not None:
            try:
                self._win.on_top = flag
            except Exception:  # noqa: BLE001
                apply_topmost(flag)
        else:
            apply_topmost(flag)
        self._state["topmost"] = flag
        save_state(self._state)
        return flag

    def get_state(self):
        return {
            "alpha": int(self._state.get("alpha", 75)),
            "topmost": bool(self._state.get("topmost", False)),
            "x": self._state.get("x"),
            "y": self._state.get("y"),
            "ok": True,
            "service": api_ok(),
        }

    # ── 相关文件 ──
    def pick_files(self):
        """弹系统选文件框，返回 [{name, path}]。"""
        if not self._win:
            return []
        try:
            import webview

            picked = self._win.create_file_dialog(
                webview.OPEN_DIALOG, allow_multiple=True,
                file_types=("所有文件 (*.*)",),
            )
        except Exception:  # noqa: BLE001
            return []
        if not picked:
            return []
        if isinstance(picked, str):
            picked = [picked]
        return [{"name": os.path.basename(p), "path": p} for p in picked]

    def open_file(self, path):
        """用系统默认程序打开文件 / 打开所在文件夹。"""
        p = str(path or "")
        if not p or not os.path.exists(p):
            return {"ok": False, "error": "文件不在了喵，可能被移动或删除"}
        try:
            os.startfile(p)  # noqa: S606
            return {"ok": True}
        except Exception as e:  # noqa: BLE001
            return {"ok": False, "error": str(e)}

    def reveal_file(self, path):
        """在资源管理器里定位这个文件。"""
        p = str(path or "")
        if not p or not os.path.exists(p):
            return {"ok": False, "error": "文件不在了喵"}
        try:
            subprocess.Popen(["explorer", "/select,", os.path.normpath(p)])
            return {"ok": True}
        except Exception as e:  # noqa: BLE001
            return {"ok": False, "error": str(e)}

    def status(self):
        return {"ok": True, "service": api_ok()}
