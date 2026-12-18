#!/usr/bin/env python3
"""知识库的日程表 / 待办存储（零依赖，纯标准库）。

数据落在 data/todos.json，结构：

    {
      "version": 1,
      "tasks": [
        {
          "id": "t_20261210_131500_a1b2",
          "title": "任务A",
          "kind": "todo",              # todo=待办 / event=日程
          "due": "2026-12-12T18:00",   # 截止时间，可空
          "start": "",                 # 日程开始时间，可空
          "subs": [{"t": "查资料", "done": true}],
          "done": false,
          "note": "",
          "created": "2026-12-10T13:15:00"
        }
      ]
    }

进度一律由子项算：勾了 2 个、共 3 个 → 2/3。
"""

from __future__ import annotations

import json
import os
import re
import threading
import time
import uuid
from datetime import datetime
from pathlib import Path

DATA_DIR = Path(os.environ.get("KB_DATA_DIR") or (Path(__file__).resolve().parent / "data"))
TODO_FILE = DATA_DIR / "todos.json"

_LOCK = threading.RLock()
_CACHE: dict | None = None

MAX_TASKS = 500
MAX_SUBS = 60
MAX_FILES = 20
MAX_TITLE = 200


# ─────────────────────── 基础读写 ───────────────────────
def _now_iso() -> str:
    return datetime.now().replace(microsecond=0).isoformat()


def _clean_text(v, limit: int = MAX_TITLE) -> str:
    s = str(v or "").strip()
    s = re.sub(r"[\r\n\t]+", " ", s)
    return s[:limit]


def _clean_dt(v) -> str:
    """把 '2026-12-12T18:00' / '2026-12-12 18:00' / '2026-12-12' 统一成 ISO 分钟精度。"""
    s = str(v or "").strip()
    if not s:
        return ""
    s = s.replace("/", "-").replace(" ", "T")
    for fmt in ("%Y-%m-%dT%H:%M:%S", "%Y-%m-%dT%H:%M", "%Y-%m-%d"):
        try:
            return datetime.strptime(s, fmt).replace(microsecond=0).isoformat()
        except ValueError:
            continue
    return ""


def _empty() -> dict:
    return {"version": 1, "tasks": [], "trash": []}


def load() -> dict:
    global _CACHE
    with _LOCK:
        if _CACHE is not None:
            return _CACHE
        if not TODO_FILE.exists():
            _CACHE = _empty()
            return _CACHE
        try:
            raw = json.loads(TODO_FILE.read_text(encoding="utf-8"))
        except Exception:  # noqa: BLE001
            # 坏文件先备份，别把用户数据直接抹掉
            try:
                TODO_FILE.replace(TODO_FILE.with_suffix(".broken.json"))
            except Exception:  # noqa: BLE001
                pass
            raw = _empty()
        if not isinstance(raw, dict) or not isinstance(raw.get("tasks"), list):
            raw = _empty()
        raw.setdefault("version", 1)
        if not isinstance(raw.get("trash"), list):
            raw["trash"] = []
        _CACHE = raw
        return _CACHE


def _save(data: dict) -> None:
    global _CACHE
    with _LOCK:
        DATA_DIR.mkdir(parents=True, exist_ok=True)
        tmp = TODO_FILE.with_suffix(".tmp")
        tmp.write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding="utf-8")
        os.replace(tmp, TODO_FILE)
        _CACHE = data


# ─────────────────────── 规范化 ───────────────────────
def _norm_task(t: dict, *, new: bool = False) -> dict:
    kind = "event" if str(t.get("kind") or "").lower() in ("event", "日程") else "todo"
    subs = []
    for s in (t.get("subs") or [])[:MAX_SUBS]:
        if isinstance(s, dict):
            text = _clean_text(s.get("t") or s.get("title") or "")
            done = bool(s.get("done"))
        else:
            text, done = _clean_text(s), False
        if text:
            subs.append({"t": text, "done": done})

    files = []
    for f in (t.get("files") or [])[:MAX_FILES]:
        if isinstance(f, dict):
            path = _clean_text(f.get("path"), 500)
            name = _clean_text(f.get("name") or Path(path).name, 200)
        else:
            path = _clean_text(f, 500)
            name = Path(path).name
        if path:
            files.append({"name": name, "path": path})

    return {
        "id": str(t.get("id") or (f"t_{time.strftime('%Y%m%d_%H%M%S')}_{uuid.uuid4().hex[:4]}" if new else "")),
        "title": _clean_text(t.get("title") or t.get("name") or "没写的任务"),
        "kind": kind,
        "due": _clean_dt(t.get("due")),
        "start": _clean_dt(t.get("start")),
        "subs": subs,
        "files": files,
        "done": bool(t.get("done")),
        "note": _clean_text(t.get("note"), 500),
        "created": str(t.get("created") or _now_iso()),
    }


def progress(task: dict) -> tuple[int, int]:
    """(已完成, 总数)。没有子项时退化成 0/1 或 1/1。"""
    subs = task.get("subs") or []
    if not subs:
        return (1 if task.get("done") else 0, 1)
    return (sum(1 for s in subs if s.get("done")), len(subs))


# ─────────────────────── 对外操作 ───────────────────────
def list_tasks() -> dict:
    data = load()
    tasks = data.get("tasks") or []
    for t in tasks:
        d, n = progress(t)
        t["progress"] = {"done": d, "total": n, "text": f"{d}/{n}"}
    trash = data.get("trash") or []
    for t in trash:
        d, n = progress(t)
        t["progress"] = {"done": d, "total": n, "text": f"{d}/{n}"}
    return {"ok": True, "tasks": tasks, "trash": trash, "file": str(TODO_FILE)}


def _find(data: dict, task_id: str) -> dict | None:
    for t in data.get("tasks") or []:
        if t.get("id") == task_id:
            return t
    return None


def add_task(payload: dict) -> dict:
    data = load()
    tasks = data.setdefault("tasks", [])
    if len(tasks) >= MAX_TASKS:
        raise ValueError(f"任务太多啦（上限 {MAX_TASKS} 条），先清一点喵")
    task = _norm_task(payload, new=True)
    tasks.append(task)
    _save(data)
    return {"ok": True, "task": task}


def update_task(task_id: str, patch: dict) -> dict:
    data = load()
    task = _find(data, task_id)
    if task is None:
        raise ValueError("找不到这个任务")
    merged = dict(task)
    for k in ("title", "kind", "note"):
        if k in patch:
            merged[k] = patch[k]
    for k in ("due", "start"):
        if k in patch:
            merged[k] = patch[k]
    if "subs" in patch:
        merged["subs"] = patch["subs"]
    if "files" in patch:
        merged["files"] = patch["files"]
    if "done" in patch:
        merged["done"] = patch["done"]
    fresh = _norm_task(merged)
    fresh["id"] = task["id"]
    fresh["created"] = task.get("created") or fresh["created"]
    data["tasks"][data["tasks"].index(task)] = fresh
    _save(data)
    return {"ok": True, "task": fresh}


def delete_task(task_id: str) -> dict:
    """删除 = 进回收站，能恢复。"""
    data = load()
    task = _find(data, task_id)
    if task is None:
        raise ValueError("找不到这个任务")
    data["tasks"].remove(task)
    gone = dict(task)
    gone["deleted_at"] = _now_iso()
    trash = data.setdefault("trash", [])
    trash.insert(0, gone)
    del trash[200:]  # 回收站最多留 200 条
    _save(data)
    return {"ok": True, "deleted": task_id, "trash": len(trash)}


def restore_task(task_id: str) -> dict:
    data = load()
    trash = data.setdefault("trash", [])
    for t in trash:
        if t.get("id") == task_id:
            trash.remove(t)
            t.pop("deleted_at", None)
            t.pop("progress", None)
            data.setdefault("tasks", []).append(t)
            _save(data)
            return {"ok": True, "restored": t}
    raise ValueError("回收站里没有这一条")


def purge_task(task_id: str) -> dict:
    data = load()
    trash = data.setdefault("trash", [])
    before = len(trash)
    data["trash"] = [t for t in trash if t.get("id") != task_id]
    if len(data["trash"]) == before:
        raise ValueError("回收站里没有这一条")
    _save(data)
    return {"ok": True, "purged": task_id}


def empty_trash() -> dict:
    data = load()
    n = len(data.get("trash") or [])
    data["trash"] = []
    _save(data)
    return {"ok": True, "purged": n}


def toggle_sub(task_id: str, index: int) -> dict:
    data = load()
    task = _find(data, task_id)
    if task is None:
        raise ValueError("找不到这个任务")
    subs = task.get("subs") or []
    if index < 0 or index >= len(subs):
        raise ValueError("子项序号越界")
    subs[index]["done"] = not subs[index].get("done")
    # 子项全勾上就顺手把任务标完成，反之取消
    if subs:
        task["done"] = all(s.get("done") for s in subs)
    _save(data)
    return {"ok": True, "task": task}


def toggle_done(task_id: str) -> dict:
    data = load()
    task = _find(data, task_id)
    if task is None:
        raise ValueError("找不到这个任务")
    task["done"] = not task.get("done")
    # 任务打勾时把子项一起打勾；取消时只取消任务本身
    if task["done"]:
        for s in task.get("subs") or []:
            s["done"] = True
    _save(data)
    return {"ok": True, "task": task}


def add_sub(task_id: str, text: str) -> dict:
    data = load()
    task = _find(data, task_id)
    if task is None:
        raise ValueError("找不到这个任务")
    text = _clean_text(text)
    if not text:
        raise ValueError("子项不能为空")
    subs = task.setdefault("subs", [])
    if len(subs) >= MAX_SUBS:
        raise ValueError(f"子项太多啦（上限 {MAX_SUBS} 个）")
    subs.append({"t": text, "done": False})
    task["done"] = False
    _save(data)
    return {"ok": True, "task": task}


def remove_sub(task_id: str, index: int) -> dict:
    data = load()
    task = _find(data, task_id)
    if task is None:
        raise ValueError("找不到这个任务")
    subs = task.get("subs") or []
    if index < 0 or index >= len(subs):
        raise ValueError("子项序号越界")
    subs.pop(index)
    if subs:
        task["done"] = all(s.get("done") for s in subs)
    _save(data)
    return {"ok": True, "task": task}


def attach_file(task_id: str, path: str) -> dict:
    data = load()
    task = _find(data, task_id)
    if task is None:
        raise ValueError("找不到这个任务")
    path = _clean_text(path, 500)
    if not path:
        raise ValueError("路径不能为空")
    files = task.setdefault("files", [])
    if len(files) >= MAX_FILES:
        raise ValueError(f"附件太多啦（上限 {MAX_FILES} 个）")
    if any(f.get("path") == path for f in files):
        return {"ok": True, "task": task}
    files.append({"name": Path(path).name, "path": path})
    _save(data)
    return {"ok": True, "task": task}


def detach_file(task_id: str, path: str) -> dict:
    data = load()
    task = _find(data, task_id)
    if task is None:
        raise ValueError("找不到这个任务")
    before = len(task.get("files") or [])
    task["files"] = [f for f in (task.get("files") or []) if f.get("path") != path]
    if len(task["files"]) == before:
        raise ValueError("没有这个附件")
    _save(data)
    return {"ok": True, "task": task}


def handle(body: dict) -> dict:
    """统一入口：POST /api/todos 的 body 就是 {op: ..., ...}。"""
    op = str(body.get("op") or "list").strip().lower()
    if op in ("list", ""):
        return list_tasks()
    if op == "add":
        return add_task(body.get("task") or body)
    if op == "update":
        return update_task(str(body.get("id") or ""), body.get("patch") or body)
    if op in ("delete", "remove"):
        return delete_task(str(body.get("id") or ""))
    if op == "restore":
        return restore_task(str(body.get("id") or ""))
    if op == "purge":
        return purge_task(str(body.get("id") or ""))
    if op == "empty_trash":
        return empty_trash()
    if op == "toggle_sub":
        return toggle_sub(str(body.get("id") or ""), int(body.get("index") or 0))
    if op == "toggle_done":
        return toggle_done(str(body.get("id") or ""))
    if op == "add_sub":
        return add_sub(str(body.get("id") or ""), body.get("text") or "")
    if op == "remove_sub":
        return remove_sub(str(body.get("id") or ""), int(body.get("index") or 0))
    if op == "attach_file":
        return attach_file(str(body.get("id") or ""), body.get("path") or "")
    if op == "detach_file":
        return detach_file(str(body.get("id") or ""), body.get("path") or "")
    raise ValueError(f"不认识的 op：{op}")