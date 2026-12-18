"""Provider 适配层：把 AstrBot 的 EmbeddingProvider / RerankProvider / Provider
换成本机实现 —— 嵌入走 Ollama 的 /api/embed，对话走 Ollama 的 /api/chat。
"""
from __future__ import annotations

import abc
import asyncio
import json
import os
import urllib.request
from typing import Any

from . import logger

OLLAMA_BASE = os.environ.get("OLLAMA_URL", "http://127.0.0.1:11434").rstrip("/")
EMBED_MODEL = os.environ.get("KB_EMBED_MODEL", "qwen3-embedding:0.6b")
EMBED_DIM = int(os.environ.get("KB_EMBED_DIM", "1024"))
CHAT_MODEL = os.environ.get("KB_CHAT_MODEL", "qwen3:4b")


def _post(path: str, payload: dict, timeout: float = 300.0) -> dict:
    data = json.dumps(payload).encode("utf-8")
    req = urllib.request.Request(
        OLLAMA_BASE + path,
        data=data,
        headers={"Content-Type": "application/json"},
        method="POST",
    )
    with urllib.request.urlopen(req, timeout=timeout) as r:
        return json.loads(r.read().decode("utf-8"))


class AbstractProvider(abc.ABC):
    def __init__(self, provider_config: dict | None = None) -> None:
        self.provider_config = provider_config or {}
        self.model_name = ""

    def set_model(self, name: str) -> None:
        self.model_name = name

    def get_model(self) -> str:
        return self.model_name


class EmbeddingProvider(AbstractProvider):
    @abc.abstractmethod
    async def get_embedding(self, text: str) -> list[float]: ...

    @abc.abstractmethod
    async def get_embeddings(self, text: list[str]) -> list[list[float]]: ...

    @abc.abstractmethod
    def get_dim(self) -> int: ...

    async def get_embeddings_batch(
        self,
        texts: list[str],
        batch_size: int = 16,
        tasks_limit: int = 3,
        max_retries: int = 3,
        progress_callback=None,
    ) -> list[list[float]]:
        """分批取向量，保持顺序，失败重试。"""
        out: list[list[float]] = []
        total = len(texts)
        done = 0
        for i in range(0, total, batch_size):
            batch = texts[i : i + batch_size]
            for attempt in range(max_retries):
                try:
                    out.extend(await self.get_embeddings(batch))
                    break
                except Exception as e:  # noqa: BLE001
                    if attempt == max_retries - 1:
                        raise
                    logger.warning("embedding 批次失败，重试 %s: %r", attempt + 1, e)
                    await asyncio.sleep(1.5 * (attempt + 1))
            done += len(batch)
            if progress_callback:
                try:
                    r = progress_callback(done, total)
                    if asyncio.iscoroutine(r):
                        await r
                except Exception:  # noqa: BLE001
                    pass
        return out


class RerankProvider(AbstractProvider):
    @abc.abstractmethod
    async def rerank(self, query: str, documents: list[str]) -> list[Any]: ...


class Provider(AbstractProvider):
    """对话模型（用于“文本修复/清洗”这类可选环节）。"""

    async def text_chat(self, prompt: str, system_prompt: str | None = None, **kw) -> str:
        msgs = []
        if system_prompt:
            msgs.append({"role": "system", "content": system_prompt})
        msgs.append({"role": "user", "content": prompt})
        resp = await asyncio.to_thread(
            _post, "/api/chat", {"model": CHAT_MODEL, "messages": msgs, "stream": False}
        )
        return (resp.get("message") or {}).get("content", "")


# 兼容 kb_helper 里的 `Provider as LLMProvider` 写法
LLMProvider = Provider


class OllamaEmbedding(EmbeddingProvider):
    """走 Ollama /api/embed 的本地嵌入。"""

    def __init__(self, model: str = EMBED_MODEL, dim: int = EMBED_DIM) -> None:
        super().__init__({"model": model})
        self.model_name = model
        self._dim = dim

    async def get_encoding(self, text: str) -> list[float]:  # 兼容旧名
        return await self.get_embedding(text)

    async def get_embedding(self, text: str) -> list[float]:
        vecs = await self.get_embeddings([text])
        return vecs[0]

    async def get_embeddings(self, text: list[str]) -> list[list[float]]:
        if not text:
            return []
        resp = await asyncio.to_thread(
            _post, "/api/embed", {"model": self.model_name, "input": text}
        )
        embs = resp.get("embeddings")
        if not embs:
            # 老接口兜底
            one = await asyncio.to_thread(
                _post, "/api/embeddings", {"model": self.model_name, "prompt": text[0]}
            )
            embs = [one.get("embedding", [])]
        if embs and len(embs[0]) > 0:
            self._dim = len(embs[0])
        return embs

    def get_dim(self) -> int:
        return self._dim


class NullRerank(RerankProvider):
    async def rerank(self, query: str, documents: list[str]) -> list[Any]:
        return []


class ProviderManager:
    """最小 ProviderManager：按 id 查 provider。"""

    def __init__(self, providers: dict[str, Any] | None = None) -> None:
        self._providers: dict[str, Any] = providers or {}

    def register(self, pid: str, provider: Any) -> None:
        self._providers[pid] = provider

    async def get_provider_by_id(self, pid: str, *a, **kw) -> Any:
        p = self._providers.get(pid)
        if p is None:
            logger.debug("provider id 未注册: %s", pid)
        return p

    def get_all(self) -> dict[str, Any]:
        return dict(self._providers)