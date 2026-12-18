class KnowledgeBaseUploadError(Exception):
    """知识库上传/解析失败（保持与 AstrBot 相同的关键字参数签名）。"""

    def __init__(self, *, stage: str = "", user_message: str = "", details: dict | None = None):
        self.stage = stage
        self.user_message = user_message
        self.details = details or {}
        super().__init__(user_message or stage or "knowledge base upload failed")