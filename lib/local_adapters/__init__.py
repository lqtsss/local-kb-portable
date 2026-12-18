"""本地适配层：把 AstrBot 框架依赖替换成本机实现。

导出名字保持与 astrbot.core 一致（logger、exceptions、paths、providers），
这样从 AstrBot 抄来的知识库代码只需改 import 前缀即可运行。
"""
import logging

logger = logging.getLogger("kb")

__all__ = ["logger"]