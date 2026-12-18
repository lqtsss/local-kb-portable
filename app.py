#!/usr/bin/env python3
"""本地 AI 工作台 · 桌面统一入口（一个程序，两个窗口，一套后端）。

    主窗口：本地 AI 工作台（概览 / 待办·日程 / 文件 / 检索台 / 设置）
    挂件窗：待办 · 日程 悬浮窗（无边框、可拖、可调透明、可折叠）

知识库与待办日程已合并为同一个应用：
- 内置本地 web 服务（标准库 ThreadingHTTPServer），只听 127.0.0.1:8899
- 端口已被占用（比如服务已在跑）就直接复用，不重复起服务
- 两个窗口加载同一个本地服务上的页面：
      http://127.0.0.1:8899/             ← 主窗口
      http://127.0.0.1:8899/widget.html  ← 挂件
- 数据全部放在项目根目录下：data/（文档、待办、配置）与 index/（向量索引）

用法：
    python app.py            # 直接跑
    pythonw app.py           # 无控制台
    python app.py --serve    # 只跑后端服务（由自己拉起，也可手动）
"""
from __future__ import annotations

import json
import os
import subprocess
import sys
import threading
import time
import urllib.request
from pathlib import Path

HERE = Path(__file__).resolve().parent
FROZEN = getattr(sys, "frozen", False)

HOST = "127.0.0.1"
PORT = int(os.environ.get("KB_WEB_PORT", "8899"))
BASE = f"http://{HOST}:{PORT}"
MAIN_W, MAIN_H = 1140, 800
APP_NAME = "本地 AI 工作台"
EXE_NAME = "本地ai工作台.exe"


def resolve_roots() -> Path:
    """找出真正的项目根目录（数据放在它下面：data/ 与 index/）。

    优先级：环境变量 KB_ROOT → 程序所在目录 → 上一级目录。
    打包后 exe 旁边的 _internal 只是运行库，不是数据家，直接跳过。
    """
    cands: list[Path] = []
    if os.environ.get("KB_ROOT"):
        cands.append(Path(os.environ["KB_ROOT"]))
    if FROZEN:
        exe_dir = Path(sys.executable).resolve().parent
        cands += [exe_dir, exe_dir.parent]
    cands += [HERE, HERE.parent]
    for c in cands:
        if "_internal" in str(c).lower():
            continue
        try:
            if (c / "data").is_dir():
                return c
        except Exception:  # noqa: BLE001
            continue
    for c in cands:
        if "_internal" not in str(c).lower():
            return c
    return HERE


KB_ROOT = resolve_roots()
os.environ.setdefault("KB_ROOT", str(KB_ROOT))
os.environ.setdefault("KB_DATA_DIR", str(KB_ROOT / "data"))

# 打包后没有控制台，把异常写到日志里，出问题好查
LOG_FILE = KB_ROOT / "logs" / "app.log"
CONFIG_FILE = KB_ROOT / "data" / "app_config.json"


def _setup_log() -> None:
    try:
        LOG_FILE.parent.mkdir(parents=True, exist_ok=True)
        f = open(LOG_FILE, "a", encoding="utf-8", buffering=1)  # noqa: SIM115
        if FROZEN or sys.stdout is None:
            sys.stdout = f
            sys.stderr = f
        print(f"\n=== {time.strftime('%Y-%m-%d %H:%M:%S')} 启动 frozen={FROZEN} root={KB_ROOT}")

        def hook(tp, val, tb):
            import traceback

            print("".join(traceback.format_exception(tp, val, tb)), file=f)
            f.flush()

        sys.excepthook = hook
    except Exception:  # noqa: BLE001
        pass


sys.path.insert(0, str(HERE))
for _p in (HERE / "lib", KB_ROOT / "lib"):
    if _p.is_dir():
        sys.path.insert(0, str(_p))

import todos as TODOS  # noqa: E402,F401  （统一入口一并加载，确认待办模块可用）
import widget_win as WG  # noqa: E402  挂件窗口工具（位置 / 透明度 / 置顶 / 桥）


def load_cfg() -> dict:
    try:
        return json.loads(CONFIG_FILE.read_text(encoding="utf-8-sig"))  # 容忍 BOM
    except Exception:  # noqa: BLE001
        return {}


def save_cfg(cfg: dict) -> None:
    try:
        CONFIG_FILE.parent.mkdir(parents=True, exist_ok=True)
        CONFIG_FILE.write_text(
            json.dumps(cfg, ensure_ascii=False, indent=2), encoding="utf-8"
        )
    except Exception:  # noqa: BLE001
        pass


class MainApi:
    """主窗口的桥：挂件开关 + 主窗口内待办页要用到的文件对话框 / 打开文件。"""

    def __init__(self, cfg: dict, make_widget):
        self.cfg = cfg
        self.make_widget = make_widget
        self.widget = None
        self._win = None

    def bind(self, win):
        self._win = win

    # ── 挂件开关 ──
    def get_config(self):
        return {"ok": True, "widget": bool(self.cfg.get("widget", True))}

    def set_widget(self, on):
        on = bool(on)
        self.cfg["widget"] = on
        save_cfg(self.cfg)
        try:
            if on and self.widget is None:
                self.widget = self.make_widget()
            elif not on and self.widget is not None:
                self.widget.destroy()
                self.widget = None
        except Exception as e:  # noqa: BLE001
            return {"ok": False, "widget": bool(self.widget), "error": str(e)}
        return {"ok": True, "widget": on}

    # ── 待办附件：主窗口里的文件操作 ──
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
        """用系统默认程序打开文件。"""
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


# 本地回环不走系统代理（开着代理软件时也能正常探活）
_OPENER = urllib.request.build_opener(urllib.request.ProxyHandler({}))


def service_up(timeout: float = 1.5) -> bool:
    """用轻量探活接口判断后端是否在跑（/api/status 要查模型，慢，不能用来探活）。"""
    try:
        with _OPENER.open(BASE + "/api/ping", timeout=timeout) as r:
            return r.status == 200
    except Exception:  # noqa: BLE001
        return False


def _serve_only() -> int:
    """子进程模式：只跑本地 HTTP 服务（GUI 卡死也不会拖累它）。"""
    import server as WEBSRV
    from http.server import ThreadingHTTPServer

    print(f"[serve] 监听 {HOST}:{PORT}", flush=True)
    ThreadingHTTPServer((HOST, PORT), WEBSRV.Handler).serve_forever()
    return 0


def _spawn_service() -> "subprocess.Popen | None":
    """用自己再开一个进程跑服务（frozen 也能用）。"""
    try:
        flags = 0x08000000 if os.name == "nt" else 0  # CREATE_NO_WINDOW
        cmd = [sys.executable, "--serve"] if FROZEN else [sys.executable, str(HERE / "app.py"), "--serve"]
        return subprocess.Popen(
            cmd,
            cwd=str(KB_ROOT),
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            creationflags=flags,
        )
    except Exception as e:  # noqa: BLE001
        print(f"[app] 起服务进程失败：{e}", file=sys.stderr)
        return None


def start_service() -> bool:
    """探活；不在跑就起一个独立子进程跑服务（不再塞进 GUI 进程）。"""
    if service_up():
        print("[app] 复用已有服务")
        return True
    _svc = _spawn_service()
    for _ in range(60):
        if service_up(0.5):
            print("[app] 服务已就绪")
            return True
        time.sleep(0.25)
    print("[app] 后端没起来", file=sys.stderr)
    return False


def _pid_is_ours(pid: int) -> bool:
    """这个 PID 真的是本程序的进程吗（防 PID 被别的进程复用）。"""
    import ctypes
    from ctypes import wintypes

    PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
    k = ctypes.windll.kernel32
    h = k.OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, False, int(pid))
    if not h:
        return False
    try:
        buf = ctypes.create_unicode_buffer(1024)
        size = wintypes.DWORD(1024)
        if not k.QueryFullProcessImageNameW(h, 0, buf, ctypes.byref(size)):
            return False
        name = os.path.basename(buf.value).lower()
        want = EXE_NAME if FROZEN else os.path.basename(sys.executable).lower()
        return name == want
    except Exception:  # noqa: BLE001
        return False
    finally:
        try:
            k.CloseHandle(h)
        except Exception:  # noqa: BLE001
            pass


def single_instance() -> bool:
    """已经有本程序在跑就退出，避免开出两份窗口。"""
    lock = KB_ROOT / "data" / "app.pid"
    try:
        if lock.exists():
            old = int((lock.read_text(encoding="utf-8") or "0").strip() or 0)
            if old and old != os.getpid() and _pid_is_ours(old):
                return False
    except Exception:  # noqa: BLE001
        pass
    try:
        lock.parent.mkdir(parents=True, exist_ok=True)
        lock.write_text(str(os.getpid()), encoding="utf-8")
    except Exception:  # noqa: BLE001
        pass
    return True


def main() -> int:
    if "--serve" in sys.argv:
        return _serve_only()
    _setup_log()
    print("[boot] 单实例检查")
    if not single_instance():
        print("[boot] 已有实例在跑，退出")
        return 0
    print("[boot] 载入 webview")
    try:
        import webview
    except ImportError:
        print("缺 pywebview：pip install pywebview", file=sys.stderr)
        return 1

    if not start_service():
        print("[app] 后端没起来，窗口里可能显示离线", file=sys.stderr)

    state = WG.load_state()
    wx, wy = state.get("x"), state.get("y")
    cfg = load_cfg()

    def make_widget():
        """建挂件窗口（启动时 / 开关打开时都用它）。"""
        api = WG.Api(state)
        w = webview.create_window(
            "待办 · 日程",
            BASE + "/widget.html",
            width=WG.W,
            height=WG.H_OPEN,
            x=wx,
            y=wy,
            frameless=True,
            easy_drag=False,
            on_top=bool(state.get("topmost", False)),
            resizable=False,
            background_color="#181c25",
            js_api=api,
        )
        api.bind(w)

        def after():
            threading.Event().wait(1.0)
            try:
                nx, ny = WG.place_window(w, wx, wy)
                state["x"], state["y"] = nx, ny
                WG.save_state(state)
            except Exception:  # noqa: BLE001
                pass
            try:
                WG.apply_alpha(state.get("alpha", 75))
                if state.get("topmost"):
                    WG.apply_topmost(True)
            except Exception:  # noqa: BLE001
                pass

        threading.Thread(target=after, daemon=True).start()
        return w

    main_api = MainApi(cfg, make_widget)

    main_win = webview.create_window(
        APP_NAME,
        BASE + "/",
        width=MAIN_W,
        height=MAIN_H,
        min_size=(980, 660),
        background_color="#f4f6f8",
        text_select=True,
        js_api=main_api,
    )
    main_api.bind(main_win)

    # 挂件开关（默认开）
    if cfg.get("widget", True):
        main_api.widget = make_widget()
    else:
        print("[boot] 按配置不打开挂件")

    webview.start(private_mode=False, debug=False)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
