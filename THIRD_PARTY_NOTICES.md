# 第三方组件与许可声明（本地 AI 工作台 v3.0）

本程序的 `dist\本地AI工作台.exe` 为自包含单文件发布，内含下列第三方组件。各组件的版权归其作者所有，按各自许可证使用。

## 随程序分发的组件

| 组件 | 版本 | 用途 | 许可证 | 作者 / 来源 |
|---|---|---|---|---|
| .NET 8 Runtime / WPF | 8.0.x | 应用运行时与界面框架 | MIT | .NET Foundation and Contributors |
| Microsoft.ML.OnnxRuntime（含原生 onnxruntime） | 1.22.1 | 进程内 ONNX 推理引擎 | MIT | Microsoft Corporation |
| Microsoft.Data.Sqlite | 8.0.34 | SQLite ADO.NET 驱动 | MIT | Microsoft Corporation |
| SQLitePCLRaw.core / SQLitePCLRaw.provider.e_sqlite3 / SQLitePCLRaw.batteries_v2 | 2.1.13 | SQLite 原生绑定 | Apache-2.0 | Eric Sink |
| SQLite（e_sqlite3 原生库） | 3.x | 嵌入式数据库 | Public Domain | SQLite Consortium |
| UglyToad.PdfPig（含 Core / Fonts / Tokenization / Package / Tokens / DocumentLayoutAnalysis） | 0.1.16 | PDF 文本解析 | Apache-2.0 | UglyToad |
| DocumentFormat.OpenXml（含 Framework） | 3.3.0 | DOCX / XLSX 解析 | MIT | Microsoft Corporation |
| VersOne.Epub | 3.3.6 | EPUB 解析 | Unlicense | vers |
| System.Text.Encoding.CodePages | 8.0.0 | GB18030 等文本编码 | MIT | Microsoft Corporation |
| System.IO.Packaging / System.Numerics.Tensors（随 OpenXML / ONNX Runtime 传递引入） | 8.0.x / 9.x | 支持库 | MIT | Microsoft Corporation |
| bge-small-zh-v1.5 向量模型（int8 量化 ONNX + 词表） | v1.5 | 内置中文向量模型 | MIT | 北京智源人工智能研究院（BAAI）；ONNX 量化转换版来自 Hugging Face `Xenova/bge-small-zh-v1.5` |

## 不随程序分发、由用户自备的外部模型（`models\` 目录）

`dist\本地AI工作台.exe` **不包含**下列模型文件；它们放在工作台的 `models\` 目录下由用户自行下载/选择，仅在本地运行：

| 组件 | 来源 | 用途 | 许可证 | 作者 / 来源 |
|---|---|---|---|---|
| Qwen3-Embedding-0.6B（ONNX fp32 导出） | `onnx-community/Qwen3-Embedding-0.6B-ONNX`（Hugging Face / hf-mirror），约 2.4 GB | 1024 维文本向量（last-token 池化、可带指令前缀） | Apache-2.0 | 阿里巴巴通义千问团队（Qwen Team）；ONNX 转换来自 `onnx-community` |
| Qwen3-Embedding-0.6B 的其它量化导出（q8 / int8 / q4 / fp16） | 同上仓库 | 备选（实测 int8/q4 精度有损，程序默认使用 fp32 导出） | Apache-2.0 | 同上 |

若对外分发包含上述模型文件的工作台目录，请随附 Apache-2.0 许可证与模型来源说明。

## 许可证要点

- **MIT**：允许使用、复制、修改、合并、发布、分发、再许可及销售，需保留版权声明与许可声明；软件按“原样”提供，不附带任何明示或默示担保。
- **Apache-2.0**（PdfPig、SQLitePCLRaw）：允许商用与再分发，需保留版权、许可文本及 NOTICE（如有），修改过的文件需注明；同样不附带担保。
- **Unlicense**（VersOne.Epub）：贡献者放弃版权，置于公有领域。
- **SQLite**：公有领域。

各许可证全文可从对应 NuGet 包（`*.nupkg` 内 LICENSE 文件）或官方仓库获取；`C:\Users\<用户>\.nuget\packages\` 下保留了还原的包与许可文件。

## 关于本程序自身代码

本程序界面与知识库源码位于 `native\Workbench\` 与 `native\KbTool\`（C# / WPF / .NET 8），由项目作者编写；
旧版 Python 实现（`app.py`、`server.py`、`kb.py`、`lib\`、`web\` 等）保留在仓库中仅作历史备份，不包含在发布版 exe 内，也不被发布版运行时调用。
若对外分发本程序，请同时附带本声明文件与 `README.md`。
