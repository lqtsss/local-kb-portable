#!/usr/bin/env python3
"""本地 AI 工作台 · 本地 HTTP 服务（知识库 + 待办日程 共用一套后端，只用标准库）。

启动后访问 http://127.0.0.1:8899
    /            主界面（概览 / 待办·日程 / 文件 / 检索台 / 设置）
    /widget.html 待办 · 日程悬浮挂件
"""
from __future__ import annotations

import asyncio
import base64
import io
import json
import os
import subprocess
import sys
import threading
import time
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import parse_qs, unquote, urlparse

ROOT = Path(__file__).resolve().parent
sys.path.insert(0, str(ROOT))
sys.path.insert(0, str(ROOT / "lib"))

try:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    sys.stderr.reconfigure(encoding="utf-8", errors="replace")
except Exception:  # noqa: BLE001
    pass

import kb as KBMOD  # noqa: E402
import todos as TODOS  # noqa: E402
from local_adapters.providers import CHAT_MODEL, EMBED_DIM, EMBED_MODEL, OLLAMA_BASE  # noqa: E402

HOST = "127.0.0.1"
PORT = int(os.environ.get("KB_WEB_PORT", "8899"))
WEB_DIR = ROOT / "web"

# ── Ollama 进程控制 ───────────────────────────────────
OLLAMA_EXE = Path(os.environ.get("LOCALAPPDATA", "")) / "Programs" / "Ollama" / "ollama.exe"
OLLAMA_MODELS_DIR = os.environ.get("OLLAMA_MODELS") or os.path.expanduser(r"~\Desktop\ollama")

LOOP = asyncio.new_event_loop()
threading.Thread(target=LOOP.run_forever, daemon=True).start()

_mgr = None
_helper = None


async def _ctx():
    global _mgr, _helper
    if _mgr is None:
        _mgr, _helper = await KBMOD.open_kb()
    return _mgr, _helper


def run_async(coro, timeout: int = 900):
    return asyncio.run_coroutine_threadsafe(coro, LOOP).result(timeout=timeout)


def http_json(url: str, timeout: float = 8.0):
    with urllib.request.urlopen(url, timeout=timeout) as r:
        return json.loads(r.read().decode("utf-8"))


def _iso(v):
    try:
        return v.isoformat(sep=" ", timespec="seconds")
    except Exception:  # noqa: BLE001
        return str(v)[:19]


def _human(n) -> str:
    try:
        n = float(n)
    except Exception:  # noqa: BLE001
        return "-"
    for unit in ("B", "KB", "MB", "GB"):
        if n < 1024 or unit == "GB":
            return f"{n:.0f}{unit}" if unit == "B" else f"{n:.1f}{unit}"
        n /= 1024
    return f"{n:.1f}GB"


# ─────────────────────── 业务接口 ───────────────────────
def _ollama_online() -> bool:
    try:
        http_json(OLLAMA_BASE + "/api/tags", timeout=2.5)
        return True
    except Exception:  # noqa: BLE001
        return False


def _ollama_loaded() -> list[str]:
    try:
        d = http_json(OLLAMA_BASE + "/api/ps", timeout=2.5)
        return [m.get("name") for m in d.get("models", []) if m.get("name")]
    except Exception:  # noqa: BLE001
        return []


def api_ollama_state() -> dict:
    online = _ollama_online()
    return {
        "online": online,
        "exe": str(OLLAMA_EXE),
        "exe_exists": OLLAMA_EXE.exists(),
        "models_dir": OLLAMA_MODELS_DIR,
        "want_model": EMBED_MODEL,
        "loaded": _ollama_loaded() if online else [],
    }


def api_ollama_start() -> dict:
    if _ollama_online():
        return {"online": True, "already": True, "loaded": _ollama_loaded()}
    if not OLLAMA_EXE.exists():
        raise RuntimeError(f"找不到 ollama.exe：{OLLAMA_EXE}")
    env = os.environ.copy()
    env["OLLAMA_MODELS"] = OLLAMA_MODELS_DIR
    flags = 0x00000008 | 0x08000000  # DETACHED_PROCESS | CREATE_NO_WINDOW
    subprocess.Popen(
        [str(OLLAMA_EXE), "serve"],
        env=env,
        creationflags=flags,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
        stdin=subprocess.DEVNULL,
    )
    for _ in range(40):
        time.sleep(1)
        if _ollama_online():
            break
    return {"online": _ollama_online(), "loaded": _ollama_loaded()}


def api_ollama_warm() -> dict:
    if not _ollama_online():
        raise RuntimeError("Ollama 服务没在跑，请先点「启动」")
    req = urllib.request.Request(
        OLLAMA_BASE + "/api/embed",
        data=json.dumps({"model": EMBED_MODEL, "input": "warmup"}).encode("utf-8"),
        headers={"Content-Type": "application/json"},
    )
    with urllib.request.urlopen(req, timeout=300) as r:
        r.read()
    return {"online": True, "loaded": _ollama_loaded()}


def api_ollama_stop() -> dict:
    subprocess.run(["taskkill", "/IM", "ollama.exe", "/F"], capture_output=True)
    time.sleep(1.2)
    return {"online": _ollama_online(), "loaded": []}


async def api_status():
    mgr, helper = await _ctx()
    kb = helper.kb
    docs = await helper.list_documents(limit=100000)

    ollama = {"online": False, "base": OLLAMA_BASE, "models": [], "loaded": []}
    try:
        tags = http_json(OLLAMA_BASE + "/api/tags")
        ollama["online"] = True
        ollama["loaded"] = _ollama_loaded()
        for m in tags.get("models", []):
            ollama["models"].append(
                {
                    "name": m.get("name"),
                    "size": _human(m.get("size", 0)),
                    "modified": _iso(m.get("modified_at", "")),
                }
            )
    except Exception:  # noqa: BLE001
        pass

    names = {m["name"] for m in ollama["models"]}
    providers = []

    providers.append(
        {
            "label": "本地 Ollama",
            "kind": "embedding",
            "base": OLLAMA_BASE,
            "model": EMBED_MODEL,
            "ready": EMBED_MODEL in names,
            "in_use": True,
            "note": f"{EMBED_DIM} 维 · 免费",
        }
    )

    for i, (base, key, model) in enumerate(KBMOD.llm_candidates()):
        if "qianwen" in base:
            label = "千问 TokenPlan"
        elif "deepseek.com" in base:
            label = "DeepSeek 官方"
        else:
            label = "自定义接口"
        masked = (key[:6] + "…" + key[-4:]) if len(key) > 12 else "已配置"
        providers.append(
            {
                "label": label,
                "kind": "chat",
                "base": base,
                "model": model,
                "ready": True,
                "in_use": i == 0,
                "note": masked,
            }
        )

    providers.append(
        {
            "label": "本地 Ollama 对话",
            "kind": "chat",
            "base": OLLAMA_BASE,
            "model": CHAT_MODEL,
            "ready": CHAT_MODEL in names,
            "in_use": False,
            "note": "未下载模型" if CHAT_MODEL not in names else "可离线使用",
        }
    )

    if not any(p["kind"] == "chat" and p["in_use"] for p in providers):
        for p in providers:
            if p["kind"] == "chat" and p["ready"]:
                p["in_use"] = True
                break

    return {
        "ollama": ollama,
        "providers": providers,
        "stats": {
            "docs": len(docs),
            "chunks": sum(int(d.chunk_count or 0) for d in docs),
        },
        "kb": {
            "name": kb.kb_name,
            "chunk_size": kb.chunk_size,
            "chunk_overlap": kb.chunk_overlap,
            "top_k_dense": kb.top_k_dense,
            "top_k_sparse": kb.top_k_sparse,
            "top_m_final": kb.top_m_final,
        },
        "data_dir": str(KBMOD.DATA_DIR),
        "index_dir": str(ROOT / "index"),
    }


async def api_docs():
    mgr, helper = await _ctx()
    docs = await helper.list_documents(limit=2000)
    on_disk = {f.name for f in KBMOD.collect([str(KBMOD.DATA_DIR)])}
    in_db = {d.doc_name for d in docs}
    tagmap = _load_tags()
    mediamap = _load_media()
    srcmap = _load_sources()
    items = [
        {
            "name": d.doc_name,
            "type": d.file_type,
            "size": _human(d.file_size or 0),
            "chunks": int(d.chunk_count or 0),
            "created": _iso(d.created_at),
            "doc_id": d.doc_id,
            "missing": d.doc_name not in on_disk,
            "tags": (tagmap.get(d.doc_id) or {}).get("tags", []),
            "image": mediamap.get(d.doc_id),
            "folder": (srcmap.get(d.doc_id) or {}).get("folder", ""),
        }
        for d in docs
    ]
    pending = sorted(on_disk - in_db)
    return {"items": items, "pending": pending, "data_dir": str(KBMOD.DATA_DIR)}


async def api_scan():
    mgr, helper = await _ctx()
    files = KBMOD.collect([str(KBMOD.DATA_DIR)])
    existing = {d.doc_name for d in await helper.list_documents(limit=100000)}
    added, failed = [], []
    for f in files:
        if f.name in existing:
            continue
        try:
            data = f.read_bytes()
            ext = f.suffix.lstrip(".").lower()
            await helper.upload_document(file_name=f.name, file_content=data, file_type=ext)
            added.append(f.name)
        except Exception as e:  # noqa: BLE001
            failed.append({"name": f.name, "error": f"{type(e).__name__}: {e}"})
    return {"added": added, "failed": failed}


async def api_search(q: str, top: int, folder: str = ""):
    mgr, helper = await _ctx()
    want = max(int(top or 5), 1)
    res = await mgr.retrieve(
        q, [helper.kb.kb_name], top_k_fusion=30, top_m_final=max(want * 5, 25)
    )
    if not res:
        return {"hits": []}

    results = res["results"]
    if folder:
        src = _load_sources()
        allowed = {
            did
            for did, v in src.items()
            if (v.get("folder") or "").startswith(folder)
        }
        results = [r for r in results if r.get("doc_id") in allowed]

    media = _load_media()
    srcmap = _load_sources()
    hits = [
        {
            "doc": r["doc_name"],
            "chunk": r["chunk_index"],
            "score": round(float(r["score"]), 4),
            "content": r["content"][:1200],
            "folder": (srcmap.get(r.get("doc_id")) or {}).get("folder", ""),
            "image": media.get(r.get("doc_id")),
        }
        for r in results[:want]
    ]
    return {"hits": hits}


async def api_delete(doc_id: str):
    mgr, helper = await _ctx()
    await helper.delete_document(doc_id)
    return {"ok": True}


UPLOAD_DIR = KBMOD.DATA_DIR / "uploads"

# ── 图片：识别成文字入库，原图单独存放 ──────────────────
IMG_EXT = {"png", "jpg", "jpeg", "webp", "bmp", "gif"}
# 老式 Word（.doc）需要先用本机 Word/WPS 转成 docx
DOC_EXT = {"doc"}
IMAGES_DIR = KBMOD.DATA_DIR / "images"
MEDIA_FILE = ROOT / "index" / "media.json"
VL_MODEL = os.environ.get("KB_VL_MODEL", "qwen3.8-flash")
_doc_lock = threading.Lock()


def _doc_to_docx_bytes(src: Path) -> bytes:
    """老 .doc → .docx 字节（COM 转换）。

    COM 对中文路径不稳，先复制到纯 ASCII 临时目录再转。
    """
    import shutil
    import tempfile

    import win32com.client as win32

    with _doc_lock:
        tmpdir = Path(tempfile.mkdtemp(prefix="kbdoc_"))
        try:
            ascii_src = tmpdir / "in.doc"
            ascii_out = tmpdir / "out.docx"
            shutil.copy2(src, ascii_src)
            app = None
            try:
                app = win32.Dispatch("Word.Application")
                app.Visible = False
                app.DisplayAlerts = 0
                doc = app.Documents.Open(str(ascii_src), ReadOnly=True, ConfirmConversions=False)
                doc.SaveAs2(str(ascii_out), FileFormat=16)  # wdFormatDocumentDefault
                doc.Close(False)
                app.Quit()
                app = None
            finally:
                if app is not None:
                    try:
                        app.Quit()
                    except Exception:  # noqa: BLE001
                        pass
            if not ascii_out.exists():
                raise RuntimeError("转换后没有产出 docx")
            return ascii_out.read_bytes()
        finally:
            shutil.rmtree(tmpdir, ignore_errors=True)


def _load_media() -> dict:
    try:
        return json.loads(MEDIA_FILE.read_text(encoding="utf-8"))
    except Exception:  # noqa: BLE001
        return {}


def _save_media(d: dict) -> None:
    MEDIA_FILE.parent.mkdir(parents=True, exist_ok=True)
    MEDIA_FILE.write_text(json.dumps(d, ensure_ascii=False, indent=1), encoding="utf-8")


def _chat(payload: dict, timeout: int = 180) -> str:
    """调生成接口（用 curl，绕开本机 Python 的 TLS 问题）。"""
    cands = KBMOD.llm_candidates()
    if not cands:
        raise RuntimeError("没有可用的接口")
    base, key, _ = cands[0]
    cmd = [
        "curl", "-sS", "-k", "-m", str(timeout), base + "/chat/completions",
        "-H", "Content-Type: application/json",
        "-H", f"Authorization: Bearer {key}",
        "--data-binary", "@-",
    ]
    p = subprocess.run(cmd, input=json.dumps(payload).encode("utf-8"),
                       capture_output=True, timeout=timeout + 15)
    txt = p.stdout.decode("utf-8", "ignore")
    try:
        d = json.loads(txt)
    except Exception as e:  # noqa: BLE001
        raise RuntimeError(f"接口返回非 JSON：{txt[:200]}") from e
    if "choices" not in d:
        raise RuntimeError(str(d)[:300])
    return d["choices"][0]["message"]["content"]


IMG_PROMPT = (
    "把这张图片整理成 Markdown，严格按下面三节输出，不要额外解释：\n"
    "## 画面描述\n"
    "客观描述画面内容：场景、物体、界面元素、布局。（3-6 句）\n"
    "## 图中文字\n"
    "**逐字原样抄录**图中所有文字，一行一条，按阅读顺序。中文一个字都不要漏、不要改；"
    "表格用 `|` 分隔。没有文字就写「无」。\n"
    "## 类型\n"
    "判断这是什么：截图 / 票据 / 白板 / 菜单 / 照片 / 图表 / 文档扫描 等，一个词。\n"
    "看不清就写「看不清」，不要编造。"
)


def describe_image(img_bytes: bytes) -> str:
    from PIL import Image

    im = Image.open(io.BytesIO(img_bytes))
    if im.mode not in ("RGB", "L"):
        im = im.convert("RGB")
    im.thumbnail((1600, 1600))
    buf = io.BytesIO()
    im.save(buf, format="JPEG", quality=88)
    b64 = base64.b64encode(buf.getvalue()).decode()

    payload = {
        "model": VL_MODEL,
        "messages": [{
            "role": "user",
            "content": [
                {"type": "text", "text": IMG_PROMPT},
                {"type": "image_url", "image_url": {"url": "data:image/jpeg;base64," + b64}},
            ],
        }],
        "max_tokens": 1500,
    }
    return _chat(payload, timeout=240)


async def _ingest_image(name: str, data: bytes):
    from datetime import datetime

    now = datetime.now()
    sub = IMAGES_DIR / now.strftime("%Y-%m")
    sub.mkdir(parents=True, exist_ok=True)
    stem = now.strftime("%Y-%m-%d_%H%M%S") + "_" + (Path(name).stem[:40] or "image")
    ext = Path(name).suffix.lstrip(".").lower()
    img_path = sub / f"{stem}.{ext}"
    img_path.write_bytes(data)

    desc = await asyncio.to_thread(describe_image, data)

    rel = img_path.relative_to(KBMOD.DATA_DIR).as_posix()
    md = (
        "---\n"
        f"image: {rel}\n"
        f"captured_at: {now.isoformat(timespec='seconds')}\n"
        "type: 图片\n"
        "source: upload\n"
        "---\n\n"
        f"# 图片：{Path(name).name}\n\n"
        f"{desc}\n"
    )
    md_path = sub / f"{stem}.md"
    md_path.write_text(md, encoding="utf-8")

    mgr, helper = await _ctx()
    doc = await helper.upload_document(
        file_name=md_path.name, file_content=md.encode("utf-8"), file_type="md"
    )
    media = _load_media()
    media[doc.doc_id] = rel
    _save_media(media)
    return {
        "kind": "image",
        "name": md_path.name,
        "chunks": int(doc.chunk_count or 0),
        "size": len(data),
        "image": rel,
        "doc_id": doc.doc_id,
    }

# ── 标签（独立 json，不动 AstrBot 的表结构）────────────
TAGS_FILE = ROOT / "index" / "tags.json"
_tags_lock = threading.Lock()

# ── 来源文件夹（doc_id → {folder, root}）──────────────
SOURCES_FILE = ROOT / "index" / "sources.json"
_sources_lock = threading.Lock()


def _load_sources() -> dict:
    try:
        return json.loads(SOURCES_FILE.read_text(encoding="utf-8"))
    except Exception:  # noqa: BLE001
        return {}


def _save_sources(d: dict) -> None:
    SOURCES_FILE.parent.mkdir(parents=True, exist_ok=True)
    SOURCES_FILE.write_text(json.dumps(d, ensure_ascii=False, indent=1), encoding="utf-8")


def _record_source(doc_id: str, folder: str, root: str = "") -> None:
    with _sources_lock:
        d = _load_sources()
        d[doc_id] = {"folder": folder, "root": root}
        _save_sources(d)


def _folder_of(file: Path, roots: list[Path]) -> tuple[str, str]:
    """算出文件属于哪个来源文件夹（形如 黄河花园 或 黄河花园/map2cad）。"""
    for r in roots:
        try:
            rel = file.resolve().relative_to(r.resolve())
        except Exception:  # noqa: BLE001
            continue
        base = r.name if r.is_dir() else r.parent.name
        parts = [base] + list(rel.parts[:-1]) if r.is_dir() else [base]
        return "/".join([p for p in parts if p]), str(r)
    return file.parent.name, str(file.parent)


def api_folders() -> dict:
    src = _load_sources()
    counts: dict[str, int] = {}
    for v in src.values():
        f = (v.get("folder") or "").strip() or "未分类"
        counts[f] = counts.get(f, 0) + 1
    return {"folders": sorted(counts.items(), key=lambda x: (-x[1], x[0]))}


def _load_tags() -> dict:
    try:
        return json.loads(TAGS_FILE.read_text(encoding="utf-8"))
    except Exception:  # noqa: BLE001
        return {}


def _save_tags(data: dict) -> None:
    TAGS_FILE.parent.mkdir(parents=True, exist_ok=True)
    TAGS_FILE.write_text(json.dumps(data, ensure_ascii=False, indent=1), encoding="utf-8")


def api_tags_list() -> dict:
    data = _load_tags()
    counts: dict[str, int] = {}
    for v in data.values():
        for t in v.get("tags", []):
            counts[t] = counts.get(t, 0) + 1
    return {"tags": sorted(counts.items(), key=lambda x: (-x[1], x[0]))}


def api_tags_update(doc_ids: list[str], tags: list[str], op: str = "add") -> dict:
    """op: add / remove / set"""
    tags = [str(t).strip() for t in tags if str(t).strip()]
    if not doc_ids or (op != "set" and not tags):
        raise ValueError("缺少 doc_ids 或 tags")
    with _tags_lock:
        data = _load_tags()
        for did in doc_ids:
            cur = data.get(did) or {}
            lst = list(cur.get("tags") or [])
            if op == "add":
                for t in tags:
                    if t not in lst:
                        lst.append(t)
            elif op == "remove":
                lst = [x for x in lst if x not in tags]
            elif op == "set":
                lst = tags
            if lst:
                data[did] = {"tags": lst}
            else:
                data.pop(did, None)
        _save_tags(data)
    return api_tags_list()


async def api_import_paths(paths: list[str], include_images: bool = False):
    """按本地路径导入（文件夹会递归扫描），并记录来源文件夹。"""
    if not paths:
        raise ValueError("没有指定路径")
    mgr, helper = await _ctx()
    roots = [Path(p) for p in paths]
    files = KBMOD.collect([str(p) for p in paths])

    # collect() 只认文档格式，图片要单独扫
    img_files: list[Path] = []
    for r in roots:
        if r.is_file():
            if r.suffix.lstrip(".").lower() in IMG_EXT:
                img_files.append(r)
            continue
        if not r.is_dir():
            continue
        for f in r.rglob("*"):
            if not f.is_file():
                continue
            if any(x in {"node_modules", ".git", "__pycache__"} for x in f.parts):
                continue
            if f.suffix.lower().lstrip(".") in IMG_EXT:
                img_files.append(f)

    # 老式 .doc 也要单独扫（collect() 只认 docx）
    doc_files: list[Path] = []
    for r in roots:
        if r.is_file():
            if r.suffix.lstrip(".").lower() in DOC_EXT:
                doc_files.append(r)
            continue
        if not r.is_dir():
            continue
        for f in r.rglob("*"):
            if not f.is_file():
                continue
            if any(x in {"node_modules", ".git", "__pycache__"} for x in f.parts):
                continue
            if f.suffix.lower().lstrip(".") in DOC_EXT:
                doc_files.append(f)

    existing = {d.doc_name for d in await helper.list_documents(limit=100000)}
    added, failed, images_done = [], [], 0
    skipped = 0
    skipped_img = 0

    for f in files:
        ext = f.suffix.lstrip(".").lower()
        is_img = ext in IMG_EXT
        if is_img and not include_images:
            skipped_img += 1
            continue
        if not is_img and f.name in existing:
            skipped += 1
            continue
        folder, root = _folder_of(f, roots)
        try:
            data = f.read_bytes()
            if is_img:
                r = await _ingest_image(f.name, data)
                _record_source(r["doc_id"], folder, root)
                added.append({"name": r["name"], "chunks": r["chunks"], "kind": "image"})
                images_done += 1
            else:
                doc = await helper.upload_document(
                    file_name=f.name, file_content=data, file_type=ext
                )
                _record_source(doc.doc_id, folder, root)
                added.append({"name": f.name, "chunks": int(doc.chunk_count or 0), "kind": "doc"})
        except Exception as e:  # noqa: BLE001
            failed.append({"name": str(f), "error": f"{type(e).__name__}: {e}"})

    for f in img_files:
        if not include_images:
            skipped_img += 1
            continue
        folder, root = _folder_of(f, roots)
        try:
            r = await _ingest_image(f.name, f.read_bytes())
            _record_source(r["doc_id"], folder, root)
            added.append({"name": r["name"], "chunks": r["chunks"], "kind": "image"})
            images_done += 1
        except Exception as e:  # noqa: BLE001
            failed.append({"name": str(f), "error": f"{type(e).__name__}: {e}"})

    # 老式 .doc：collect() 扫不到，先转 docx 再入库
    for f in doc_files:
        folder, root = _folder_of(f, roots)
        new_name = f.stem + ".docx"
        if new_name in existing:
            skipped += 1
            continue
        try:
            data = await asyncio.to_thread(_doc_to_docx_bytes, f)
            doc = await helper.upload_document(
                file_name=new_name, file_content=data, file_type="docx"
            )
            _record_source(doc.doc_id, folder, root)
            added.append({"name": new_name, "chunks": int(doc.chunk_count or 0), "kind": "doc"})
        except Exception as e:  # noqa: BLE001
            failed.append({"name": str(f), "error": f"{type(e).__name__}: {e}"})

    return {
        "found": len(files) + len(img_files) + len(doc_files),
        "added": added,
        "failed": failed,
        "skipped": skipped,
        "skipped_images": skipped_img,
        "images_done": images_done,
    }

# ── 后台监控（网页开关控制）───────────────────────────
_watch_task = None
_watch_state = {
    "enabled": False,
    "interval": 8,
    "last_scan": "",
    "events": [],  # 最近的入库事件（新的在前）
}


def _push_event(kind: str, text: str) -> None:
    from datetime import datetime

    _watch_state["events"].insert(
        0,
        {"t": datetime.now().strftime("%H:%M:%S"), "kind": kind, "text": text},
    )
    del _watch_state["events"][40:]


async def _watch_loop() -> None:
    from datetime import datetime

    while True:
        try:
            mgr, helper = await _ctx()
            known = {d.doc_name for d in await helper.list_documents(limit=100000)}
            for f in KBMOD.collect([str(KBMOD.DATA_DIR)]):
                if f.name in known:
                    continue
                try:
                    data = f.read_bytes()
                    ext = f.suffix.lstrip(".").lower()
                    doc = await helper.upload_document(file_name=f.name, file_content=data, file_type=ext)
                    _push_event("ok", f"{f.name} → {int(doc.chunk_count or 0)} 块")
                except Exception as e:  # noqa: BLE001
                    _push_event("err", f"{f.name} 失败：{e}")
            _watch_state["last_scan"] = datetime.now().strftime("%H:%M:%S")
        except Exception as e:  # noqa: BLE001
            _push_event("err", f"扫描出错：{e}")
        await asyncio.sleep(int(_watch_state.get("interval") or 8))


async def _start_watch():
    global _watch_task
    if _watch_task is not None and not _watch_task.done():
        _watch_state["enabled"] = True
        return dict(_watch_state)
    _watch_state["enabled"] = True
    _watch_task = asyncio.create_task(_watch_loop())
    _push_event("info", "已开启自动监控")
    return dict(_watch_state)


async def _stop_watch():
    global _watch_task
    _watch_state["enabled"] = False
    if _watch_task is not None and not _watch_task.done():
        _watch_task.cancel()
    _watch_task = None
    _push_event("info", "已关闭自动监控")
    return dict(_watch_state)


def api_watch() -> dict:
    return dict(_watch_state)


async def api_upload(name: str, data: bytes):
    """网页上传一个文件：落盘到 data\\uploads 再入库。"""
    if not name or not data:
        raise ValueError("空文件")
    safe = Path(name).name  # 去掉路径，防穿越
    ext = Path(safe).suffix.lstrip(".").lower()
    if ext in IMG_EXT:
        r = await _ingest_image(safe, data)
        _record_source(r["doc_id"], "上传", str(UPLOAD_DIR))
        return r
    if ext in DOC_EXT:
        UPLOAD_DIR.mkdir(parents=True, exist_ok=True)
        dest = UPLOAD_DIR / safe
        i = 1
        while dest.exists():
            dest = UPLOAD_DIR / f"{Path(safe).stem}({i}){Path(safe).suffix}"
            i += 1
        dest.write_bytes(data)
        docx = await asyncio.to_thread(_doc_to_docx_bytes, dest)
        new_name = dest.stem + ".docx"
        mgr, helper = await _ctx()
        doc = await helper.upload_document(
            file_name=new_name, file_content=docx, file_type="docx"
        )
        _record_source(doc.doc_id, "上传", str(UPLOAD_DIR))
        return {
            "name": new_name,
            "chunks": int(doc.chunk_count or 0),
            "size": len(data),
            "converted_from": safe,
        }
    if ext not in {e.lstrip(".") for e in KBMOD.SUPPORTED}:
        raise ValueError(f"不支持的格式：.{ext}")

    UPLOAD_DIR.mkdir(parents=True, exist_ok=True)
    dest = UPLOAD_DIR / safe
    i = 1
    while dest.exists():
        dest = UPLOAD_DIR / f"{Path(safe).stem}({i}){Path(safe).suffix}"
        i += 1
    dest.write_bytes(data)

    mgr, helper = await _ctx()
    doc = await helper.upload_document(file_name=dest.name, file_content=data, file_type=ext)
    _record_source(doc.doc_id, "上传", str(UPLOAD_DIR))
    return {"name": dest.name, "chunks": int(doc.chunk_count or 0), "size": len(data)}


# ─────────────────────── HTTP ───────────────────────
class Handler(BaseHTTPRequestHandler):
    server_version = "kb-web/0.1"

    def log_message(self, fmt, *args):  # 静音访问日志
        return

    def _send_json(self, obj, code=200):
        body = json.dumps(obj, ensure_ascii=False).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(body)

    def _send_file(self, path: Path):
        if not path.exists() or not path.is_file():
            self._send_json({"error": "not found"}, 404)
            return
        body = path.read_bytes()
        ctype = {
            ".html": "text/html; charset=utf-8",
            ".css": "text/css; charset=utf-8",
            ".js": "application/javascript; charset=utf-8",
            ".svg": "image/svg+xml",
            ".png": "image/png",
            ".jpg": "image/jpeg",
            ".jpeg": "image/jpeg",
            ".webp": "image/webp",
            ".bmp": "image/bmp",
            ".gif": "image/gif",
            ".ico": "image/x-icon",
        }.get(path.suffix.lower(), "application/octet-stream")
        self.send_response(200)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def _body(self) -> dict:
        n = int(self.headers.get("Content-Length") or 0)
        if not n:
            return {}
        raw = self.rfile.read(n).decode("utf-8", "replace")
        try:
            return json.loads(raw)
        except Exception:  # noqa: BLE001
            return {}

    def do_GET(self):  # noqa: N802
        u = urlparse(self.path)
        qs = parse_qs(u.query)
        one = lambda k, d="": (qs.get(k) or [d])[0]  # noqa: E731
        try:
            if u.path in ("/", "/index.html"):
                self._send_file(WEB_DIR / "index.html")
            elif u.path in ("/widget", "/widget.html"):
                self._send_file(WEB_DIR / "widget.html")
            elif u.path == "/favicon.ico":
                self._send_file(ROOT / "assets" / "kb.ico")
            elif u.path == "/img":
                rel = unquote(one("p"))
                base_dir = KBMOD.DATA_DIR.resolve()
                try:
                    target = (base_dir / rel).resolve()
                except Exception:  # noqa: BLE001
                    self._send_json({"error": "bad path"}, 400)
                    return
                if not str(target).startswith(str(base_dir)):
                    self._send_json({"error": "forbidden"}, 403)
                    return
                self._send_file(target)
            elif u.path == "/api/ping":
                # 轻量探活：不做任何模型/数据库检查，毫秒级返回
                self._send_json({"ok": True, "app": "workbench"})
            elif u.path == "/api/status":
                self._send_json(run_async(api_status()))
            elif u.path == "/api/docs":
                self._send_json(run_async(api_docs()))
            elif u.path == "/api/watch":
                self._send_json(api_watch())
            elif u.path == "/api/tags":
                self._send_json(api_tags_list())
            elif u.path == "/api/folders":
                self._send_json(api_folders())
            elif u.path == "/api/ollama":
                self._send_json(api_ollama_state())
            elif u.path == "/api/todos":
                self._send_json(TODOS.list_tasks())
            elif u.path == "/api/search":
                q = one("q")
                if not q:
                    self._send_json({"hits": []})
                else:
                    self._send_json(
                        run_async(
                            api_search(
                                q, int(one("top", "5") or 5), unquote(one("folder", ""))
                            )
                        )
                    )
            else:
                self._send_json({"error": "not found"}, 404)
        except Exception as e:  # noqa: BLE001
            self._send_json({"error": f"{type(e).__name__}: {e}"}, 500)

    def do_POST(self):  # noqa: N802
        u = urlparse(self.path)
        try:
            if u.path == "/api/scan":
                self._send_json(run_async(api_scan(), timeout=1800))
            elif u.path == "/api/tags":
                body = self._body()
                doc_ids = body.get("doc_ids") or ([body["doc_id"]] if body.get("doc_id") else [])
                tags = body.get("tags") or ([body["tag"]] if body.get("tag") else [])
                self._send_json(api_tags_update(doc_ids, tags, body.get("op") or "add"))
            elif u.path == "/api/import":
                body = self._body()
                paths = body.get("paths") or ([body.get("path")] if body.get("path") else [])
                paths = [p for p in paths if p]
                if not paths:
                    self._send_json({"error": "没有指定路径"}, 400)
                    return
                self._send_json(
                    run_async(
                        api_import_paths(paths, include_images=bool(body.get("include_images"))),
                        timeout=7200,
                    )
                )
            elif u.path == "/api/watch":
                body = self._body()
                enabled = bool(body.get("enabled"))
                self._send_json(run_async(_start_watch() if enabled else _stop_watch()))
            elif u.path == "/api/ollama":
                body = self._body()
                action = str(body.get("action") or "").strip()
                if action == "start":
                    self._send_json(api_ollama_start())
                elif action == "stop":
                    self._send_json(api_ollama_stop())
                elif action == "warm":
                    self._send_json(api_ollama_warm())
                else:
                    self._send_json({"error": "action 只支持 start / stop / warm"}, 400)
            elif u.path == "/api/todos":
                self._send_json(TODOS.handle(self._body()))
            elif u.path == "/api/ask":
                body = self._body()
                q = (body.get("q") or "").strip()
                if not q:
                    self._send_json({"error": "empty query"}, 400)
                    return
                hits = run_async(
                    api_search(
                        q,
                        int(body.get("top") or 5),
                        (body.get("folder") or "").strip(),
                    )
                )
                if not hits["hits"]:
                    self._send_json({"answer": "知识库里没找到相关内容喵", "hits": []})
                    return
                ctx = "\n\n".join(
                    f"[{i}] 《{h['doc']}》"
                    + (f"（来源：{h['folder']}）" if h.get("folder") else "")
                    + f" 片段#{h['chunk']}\n{h['content']}"
                    for i, h in enumerate(hits["hits"], 1)
                )
                answer = KBMOD.call_llm(KBMOD.SYS, f"【资料片段】\n{ctx}\n\n【问题】\n{q}")
                self._send_json({"answer": answer, "hits": hits["hits"]})
            elif u.path == "/api/upload":
                qs = parse_qs(u.query)
                name = unquote((qs.get("name") or [""])[0])
                n = int(self.headers.get("Content-Length") or 0)
                if n <= 0:
                    self._send_json({"error": "空文件"}, 400)
                    return
                if n > 200 * 1024 * 1024:
                    self._send_json({"error": "文件太大（>200MB）"}, 413)
                    return
                data = self.rfile.read(n)
                self._send_json(run_async(api_upload(name, data), timeout=3600))
            elif u.path == "/api/delete":
                body = self._body()
                self._send_json(run_async(api_delete(body.get("doc_id", ""))))
            else:
                self._send_json({"error": "not found"}, 404)
        except Exception as e:  # noqa: BLE001
            self._send_json({"error": f"{type(e).__name__}: {e}"}, 500)


def main() -> None:
    print("=" * 52)
    print(f"  知识库 Web 界面  →  http://{HOST}:{PORT}")
    print(f"  数据目录：{KBMOD.DATA_DIR}")
    print("  Ctrl+C 停止")
    print("=" * 52, flush=True)
    srv = ThreadingHTTPServer((HOST, PORT), Handler)
    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        print("\n已停止喵～")


if __name__ == "__main__":
    main()