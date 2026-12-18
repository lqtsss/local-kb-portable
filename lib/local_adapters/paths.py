"""路径适配：知识库数据目录固定在本程序目录下。"""
import os
from pathlib import Path

_ROOT = Path(
    os.environ.get("KB_ROOT") or Path(__file__).resolve().parent.parent.parent
)  # 默认 = 项目根目录（lib 的上两级）；打包后由启动器用 KB_ROOT 指向真身目录


def get_astrbot_knowledge_base_path() -> str:
    d = Path(os.environ.get("KB_INDEX_DIR") or (_ROOT / "index"))
    d.mkdir(parents=True, exist_ok=True)
    return str(d)


def kb_root() -> Path:
    return _ROOT


def data_dir() -> Path:
    d = Path(os.environ.get("KB_DATA_DIR") or (_ROOT / "data"))
    d.mkdir(parents=True, exist_ok=True)
    return d