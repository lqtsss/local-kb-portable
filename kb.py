#!/usr/bin/env python3
"""本地 AI 工作台 · 知识库核心（CLI + 检索/问答/导入接口，从 AstrBot 知识库模块移植）。

用法:
    kb.py add  <文件或目录> ...     导入/更新
    kb.py scan                      扫描 data/ 下全部
    kb.py search "关键词"            只检索，返回相关片段
    kb.py ask  "问题"                检索 + 生成回答
    kb.py list                      列出已入库文档
"""
from __future__ import annotations

import argparse
import asyncio
import json
import os
import re
import subprocess
import sys
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parent
sys.path.insert(0, str(ROOT / "lib"))

try:
    sys.stdout.reconfigure(encoding="utf-8")
    sys.stderr.reconfigure(encoding="utf-8")
except Exception:  # noqa: BLE001
    pass

from local_adapters import logger  # noqa: E402
from local_adapters.providers import OllamaEmbedding, ProviderManager  # noqa: E402
from kbmod.kb_mgr import KnowledgeBaseManager  # noqa: E402

KB_NAME = os.environ.get("KB_NAME", "主库")
EMBED_ID = "ollama-embed"
SUPPORTED = {".md", ".markdown", ".txt", ".rst", ".adoc", ".pdf", ".epub", ".docx", ".xlsx", ".xls"}
SKIP_DIRS = {"node_modules", ".git", "__pycache__", ".venv", "venv", "index", "lib", "logs"}

DATA_DIR = Path(os.environ.get("KB_DATA_DIR") or (ROOT / "data"))


# ───────────────────────── 基础设施 ─────────────────────────
async def open_kb() -> tuple[KnowledgeBaseManager, object]:
    pm = ProviderManager({EMBED_ID: OllamaEmbedding()})
    mgr = KnowledgeBaseManager(pm)
    await mgr.initialize()
    helper = await mgr.get_kb_by_name(KB_NAME)
    if helper is None:
        helper = await mgr.create_kb(
            KB_NAME,
            description="本地知识库",
            embedding_provider_id=EMBED_ID,
        )
        print(f"[新建知识库] {KB_NAME}")
    return mgr, helper


def collect(paths: list[str]) -> list[Path]:
    out: list[Path] = []
    for raw in paths:
        p = Path(raw)
        if not p.exists():
            print(f"  跳过（不存在）: {p}")
            continue
        if p.is_file():
            if p.suffix.lower() in SUPPORTED:
                out.append(p)
            else:
                print(f"  跳过（不支持 {p.suffix}）: {p.name}")
            continue
        for f in p.rglob("*"):
            if not f.is_file():
                continue
            if any(part in SKIP_DIRS for part in f.parts):
                continue
            if f.suffix.lower() in SUPPORTED:
                out.append(f)
    return out


# ───────────────────────── 命令 ─────────────────────────
async def cmd_add(args) -> None:
    targets = args.paths or [str(DATA_DIR)]
    files = collect(targets)
    if not files:
        print("没有可导入的文件喵")
        return
    mgr, helper = await open_kb()

    existing = {d.doc_name: d for d in await helper.list_documents(limit=10000)}
    ok = skip = 0
    for i, f in enumerate(files, 1):
        name = f.name
        if name in existing and not args.force:
            print(f"[{i}/{len(files)}] 跳过（已存在）: {name}")
            skip += 1
            continue
        try:
            data = f.read_bytes()
            ext = f.suffix.lstrip(".").lower()
            if name in existing and args.force:
                await helper.delete_document(existing[name].doc_id)
            doc = await helper.upload_document(file_name=name, file_content=data, file_type=ext)
            print(f"[{i}/{len(files)}] ✓ {name}  ({len(data)} bytes)")
            ok += 1
        except Exception as e:  # noqa: BLE001
            print(f"[{i}/{len(files)}] ✗ {name}  -> {type(e).__name__}: {e}")
    print(f"\n完成：导入 {ok} 个，跳过 {skip} 个")


async def cmd_list(args) -> None:
    mgr, helper = await open_kb()
    docs = await helper.list_documents(limit=500)
    total = await helper.count_documents()
    print(f"知识库「{KB_NAME}」共 {total} 个文档：")
    for d in docs:
        print(f"  - {d.doc_name}  [{d.file_type}]  id={d.doc_id[:8]}")


async def cmd_search(args) -> None:
    mgr, helper = await open_kb()
    res = await mgr.retrieve(args.query, [KB_NAME], top_k_fusion=20, top_m_final=args.top)
    if not res:
        print("没有检索到相关内容喵")
        return
    for i, r in enumerate(res["results"], 1):
        print(f"\n[{i}] {r['doc_name']}  片段#{r['chunk_index']}  分数={r['score']:.4f}")
        print("-" * 60)
        print(r["content"][:800])


QW_BASE = "https://token-plan.maas.qianwenaiapi.com/compatible-mode/v1"
QW_MODEL = "deepseek-v4.1-flash-1017"


def load_creds() -> dict:
    for p in (Path.home() / ".dsh" / ".credentials.yaml", ROOT / ".credentials.yaml"):
        if p.exists():
            try:
                import yaml

                return yaml.safe_load(p.read_text(encoding="utf-8", errors="ignore")) or {}
            except Exception:  # noqa: BLE001
                continue
    return {}


def llm_candidates() -> list[tuple[str, str, str]]:
    """按优先级返回 (base, key, model) 三元组。"""
    out: list[tuple[str, str, str]] = []
    env_base = os.environ.get("KB_LLM_BASE")
    env_key = os.environ.get("KB_LLM_KEY")
    env_model = os.environ.get("KB_LLM_MODEL")
    if env_base and env_key:
        out.append((env_base.rstrip("/"), env_key, env_model or QW_MODEL))

    creds = load_creds()
    refs = creds.get("refs") or {}
    qw = refs.get("QIANWEN_TOKEN_PLAN_API_KEY") or os.environ.get("QIANWEN_TOKEN_PLAN_API_KEY")
    if qw:
        out.append((QW_BASE, qw, env_model or QW_MODEL))
    ds = refs.get("DEEPSEEK_API_KEY") or os.environ.get("DEEPSEEK_API_KEY")
    if ds:
        out.append(("https://api.deepseek.com", ds, env_model or "deepseek-chat"))
    return out


def _post_json(url: str, payload: dict, key: str | None = None, timeout: int = 180) -> dict:
    """用 curl 子进程发请求。

    本机 Python 的 SSL 栈与部分服务端 TLS 协商不兼容（会 UNEXPECTED_EOF），
    而 Windows 自带的 curl（schannel）可以正常握手，所以统一走 curl。
    """
    cmd = [
        "curl", "-sS", "-k", "-m", str(timeout), "-X", "POST", url,
        "-H", "Content-Type: application/json", "--data-binary", "@-",
    ]
    if key:
        cmd += ["-H", f"Authorization: Bearer {key}"]
    p = subprocess.run(cmd, input=json.dumps(payload).encode("utf-8"), capture_output=True, timeout=timeout + 15)
    if p.returncode != 0:
        raise RuntimeError(
            p.stderr.decode("utf-8", "ignore").strip() or f"curl 退出码 {p.returncode}"
        )
    txt = p.stdout.decode("utf-8", "ignore")
    try:
        return json.loads(txt)
    except Exception as e:  # noqa: BLE001
        raise RuntimeError(f"返回不是 JSON：{txt[:300]}") from e


def call_llm(system: str, user: str) -> str:
    msgs = [
        {"role": "system", "content": system},
        {"role": "user", "content": user},
    ]
    last: Exception | None = None
    for base, key, model in llm_candidates():
        try:
            data = _post_json(
                base + "/chat/completions",
                {"model": model, "messages": msgs, "temperature": 0.2, "stream": False},
                key,
            )
            return data["choices"][0]["message"]["content"]
        except Exception as e:  # noqa: BLE001
            last = e
            print(f"[提示] {base} 失败：{e}", file=sys.stderr)

    # 本地 ollama 兜底
    try:
        data = _post_json(
            "http://127.0.0.1:11434/api/chat",
            {
                "model": os.environ.get("KB_CHAT_MODEL", "qwen3:4b"),
                "messages": msgs,
                "stream": False,
            },
            None,
            600,
        )
        return data["message"]["content"]
    except Exception as e:  # noqa: BLE001
        return f"[错误] 没有可用的生成模型（{e}；上一次：{last}）"


SYS = (
    "你是一个知识库问答助手。只能依据下面提供的【资料片段】回答。"
    "回答时用 [1][2] 标注引用的片段编号；资料里没有的内容，直接说「资料里没有提到」。"
    "不要编造。"
)


async def cmd_ask(args) -> None:
    mgr, helper = await open_kb()
    res = await mgr.retrieve(args.question, [KB_NAME], top_k_fusion=20, top_m_final=args.top)
    if not res:
        print("知识库里没找到相关内容喵")
        return
    ctx = res["context_text"]
    if args.show:
        print("===== 命中片段 =====")
        print(ctx[:2000])
        print("====================\n")
    user = f"【资料片段】\n{ctx}\n\n【问题】\n{args.question}"
    print(call_llm(SYS, user))
    if args.cite:
        print("\n参考来源：")
        for i, r in enumerate(res["results"], 1):
            print(f"  [{i}] {r['doc_name']} 片段#{r['chunk_index']}")


def main() -> None:
    ap = argparse.ArgumentParser(prog="kb", description="本地知识库")
    sub = ap.add_subparsers(dest="cmd")

    p = sub.add_parser("add", help="导入文件或目录")
    p.add_argument("paths", nargs="*")
    p.add_argument("--force", action="store_true", help="同名文件重新导入")
    p.set_defaults(func=cmd_add)

    p = sub.add_parser("scan", help="扫描 data/ 全部")
    p.add_argument("--force", action="store_true")
    p.set_defaults(func=cmd_add, paths=[])

    sub.add_parser("list", help="列出文档").set_defaults(func=cmd_list)

    p = sub.add_parser("search", help="只检索")
    p.add_argument("query")
    p.add_argument("--top", type=int, default=5)
    p.set_defaults(func=cmd_search)

    p = sub.add_parser("ask", help="检索并回答")
    p.add_argument("question")
    p.add_argument("--top", type=int, default=5)
    p.add_argument("--show", action="store_true", help="打印命中片段")
    p.add_argument("--cite", action="store_true", help="打印来源")
    p.set_defaults(func=cmd_ask)

    args = ap.parse_args()
    if not getattr(args, "func", None):
        ap.print_help()
        return
    asyncio.run(args.func(args))


if __name__ == "__main__":
    main()