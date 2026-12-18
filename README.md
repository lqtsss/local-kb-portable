# 本地 AI 工作台 v3.0（知识库 × 待办 · 日程）· 原生桌面版

把 **本地知识库**和 **待办 · 日程**（C# WPF）合并成的一个 Windows 原生桌面应用：
知识库管「记忆」（文档 / 向量检索 / 带来源问答），待办管「行动」（月历 / 任务 / 日程 / 回收站 / 桌面便签）。

从 v3.0 起，**知识库完全在进程内运行**：界面是原生 WPF，向量环境（ONNX Runtime）和默认向量模型（bge-small-zh-v1.5）直接内嵌在 exe 里。
**用户不需要安装 Python、Ollama、也没有额外运行时**——拷贝一个 exe 双击即用（首次启动会自动在 exe 旁创建 `data\`）。

> 许可证：GPL-3.0（见 `LICENSE`）；随程序分发的第三方组件与许可声明见 `THIRD_PARTY_NOTICES.md`。

> **当前配置示例**：`data\models.json` 的向量模型可切到 **Qwen3-Embedding-0.6B（ONNX fp32，1024 维）**，模型自备放在 `models\qwen3-embedding-0.6b\`（约 2.4 GB，不内嵌 exe），不再需要启动 Ollama；内置 bge-small-zh-v1.5 仍保留为可一键切回的离线备选（切换需重建索引）。

## 下载（GitHub Releases）

- 主程序：[最新 Release](https://github.com/lqtsss/local-kb-portable/releases/latest) → `local-kb-portable.exe`（自包含单文件，约 99 MB，下载后双击即用；程序内显示名为「本地 AI 工作台」）
- 外部 Agent 适配器：同页 `workbench-mcp.exe`（约 11.5 MB，可选）

---

## 快速开始

```bat
cd /d D:\workbench
dist\本地AI工作台.exe
```

- 双击打开主窗口「本地 AI 工作台」（默认还会弹出桌面便签悬浮窗；`--no-sticky` 只开主窗口）。
- 发布版是 **自包含单文件 exe（约 99 MB）**，不需要任何额外运行时。
- 数据目录就是 exe 所在目录（或向上找到的第一个含 `data\` 的目录）；也可用环境变量 `WB_ROOT` 指定。
  整个文件夹拷走即迁移；放到全新目录启动会自动生成空的 `data\kb.sqlite`、`data\models.json`、`data\todos.json`。

### 重新编译 / 发布

```bat
cd /d D:\workbench\native\Workbench
dotnet restore -r win-x64
dotnet publish -c Release -r win-x64 --self-contained true ^
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true ^
  -p:EnableCompressionInSingleFile=true -p:DebugType=none -p:DebugSymbols=false ^
  -o ..\..\dist
```

> 发布后会多出 `onnxruntime*.lib` 两个导入库文件，可删。开发调试直接 `dotnet build` 后运行 `bin\Debug\net8.0-windows\本地AI工作台.exe`。

### 模型配置与自选

首次启动会在 `data\models.json` 写入默认配置，之后可在「设置 → 模型选择（用户自选）」里用下拉框切换：

| 类别 | 可选模型 | 说明 |
|---|---|---|
| 向量模型 | **内置 · bge-small-zh-v1.5（ONNX，512 维）** | 随程序内嵌的 int8 量化模型（约 24 MB），解压即用，完全离线 |
| | **本地 ONNX · Qwen3-Embedding-0.6B（fp32，1024 维）** | 放在 `models\qwen3-embedding-0.6b\`（2.4 GB），免 Ollama，需自行下载模型文件；可一键切换 |
| | 本地 ONNX 模型目录（自定义） | 把自备模型放到 `models\<名字>\`，带 `meta.json` 即自动发现。BERT 类：`model.onnx` + `vocab.txt`，`pooling` 为 `cls` / `mean`；Qwen 类：`model.onnx`（可带 `model.onnx_data`）+ `tokenizer.json`，`pooling` 为 `last`，`query_prefix` 可选（检索查询侧自动加指令前缀） |
| | 本机 Ollama 模型 | 只探测 `http://127.0.0.1:11434/api/tags`，**不会启动/停止 Ollama**；没装也不影响使用 |
| | OpenAI 兼容接口 | 阿里百炼、硅基流动、OpenAI、本机 vLLM / LM Studio 等，填 Base URL、Key、模型名即可 |
| | 仅 BM25 | 不用向量模型，最省资源；检索自动只用关键词 |
| 问答模型 | **不生成（默认）** | 只返回检索片段；界面会提示怎么配 |
| | 本机 Ollama / OpenAI 兼容接口 | 配置后「生成回答」会把检索到的片段交给它生成；选择支持图片输入的多模态模型后，导入时勾选「AI 图片识别」即可直接调用它识别图片 / 扫描型 PDF 页面（`image_url` / `images`） |

- 向量模型与索引绑定：切换模型（或改了接口/模型名）后，设置页会提示「需重建索引」，此时检索会先降级为 BM25 关键词兜底，点击「重建向量索引」即可恢复语义检索（带进度条；内置 bge 实测约 19 ms/块，Qwen 0.6B 约 0.7–0.9 s/块，2418 块约半小时）。
- 切到「仅 BM25」再切回原向量模型不会丢索引，也无需重建。
- 添加/切换 OpenAI 兼容接口后若返回错误，状态区会直接显示 HTTP 状态码与返回片段。

## 界面（原生 WPF，.NET 8）

| 窗口 | 内容 |
|---|---|
| 主窗口「本地 AI 工作台」 | 侧栏 5 页：**概览 / 待办 · 日程 / 文件 / 检索台 / 设置**；顶栏三盏状态灯（内置运行 / 向量 N 维 或 仅 BM25 / 问答模型）+ 刷新；左下角文档数、分块数与运行状态 |
| 悬浮便签「待办 · 日程」 | 原来那个贴在桌面上的小软件：无边框、可拖、贴边吸附、鼠标离开自动收成细条、透明度 / 背景色 / 背景图 / 置顶 / 关闭收进托盘；在「设置」里开关，和主窗口待办页**共用同一个 TodoStore 与 `data\todos.json`** |

**系统托盘 · 开机自启 · 桌面快捷方式**（v3.0 系统集成）：

- 托盘：程序运行即常驻任务栏右下角（零依赖 `Shell_NotifyIcon`，单实例只有一个托盘图标，替代原悬浮便签自己的托盘）。左键点击托盘图标直接打开 / 前置主窗口；右键菜单：**打开主窗口**（默认项）、**显示 / 隐藏待办悬浮窗**、**开机自启**（勾选，程序被挪目录后提示重新登记）、**创建 / 重新创建桌面快捷方式**、**退出工作台**。收在托盘时再次双击桌面快捷方式或 exe 会唤醒已有实例的主窗口（不另开进程，也不会重复加载模型；`--minimized` 的重复触发只安静退出）。
- 关闭主窗口默认收进托盘继续后台运行（待办悬浮窗、本地接口、知识库监控不中断），首次收进托盘会弹一次气泡提示；可在 `设置 → 系统集成` 关掉这个行为（点 ✕ 直接退出）。系统关机/注销时自动放行，不会卡住关机。
- 开机自启：写入当前用户启动项 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` → `Workbench` = `"…\本地AI工作台.exe" --minimized`（无需管理员权限）；登录后以 `--minimized` 启动：主窗口不弹出、直接收进托盘，知识库与回环接口在后台初始化，待办悬浮窗按自身开关决定是否显示。`设置 → 系统集成` 与托盘菜单、悬浮窗设置里都能开关，三处状态共用同一份启动项。
- 桌面快捷方式：`设置 → 系统集成` 点「创建桌面快捷方式」（或托盘右键菜单）用系统 `WScript.Shell` 在桌面生成 `本地 AI 工作台.lnk`，目标为当前运行的 exe、起始位置为 exe 所在目录（便携版/发布版都能正确找到数据目录），不需要管理员权限。

各页功能：

- **概览**：文档数 / 分块数 / 向量维度 / 可用接口；运行状态（向量模型、问答模型、运行环境、知识库主库、索引匹配说明）；模型 / 接口表；知识库参数与数据 / 数据库目录。
- **待办 · 日程**：月历（蓝=待办、紫=日程、红=逾期，点日期筛选）、待办与日程两栏、已完成 / 回收站（恢复、彻底删）、新建 / 编辑对话框、子项勾选与进度、每 30 秒自动刷新剩余时间。
- **文件**：自动监控 data 目录开关（含上次扫描与最近事件）；选择文件（上传入库）、选择文件夹（递归导入 + 记录来源）、粘贴路径导入、扫描 data 目录；**导入开关**：图片 / 扫描型 PDF 二选一互斥——`AI 图片识别`（多模态问答模型）与 `OCR 识别`（`设置 → OCR 识别` 选本地 Windows OCR 或高精度 OCR 接口），另有独立的 `转写音频 / 视频（ASR）`；均默认关闭、仅本次导入生效，开关旁显示能力是否就绪，未就绪时导入会明确提示原因；**扫描页范围（仅 PDF）**：留空=全部，支持 `1-3,5` / `前3页`，附「前3页 / 前5页 / 全部」快捷按钮，只影响扫描型 PDF 的无文本页（文本型不受影响）；导入中状态条显示页级进度（如「第 3/12 页 OCR 识别」）并可点「取消导入」（已入库文档保留）；**同名重新识别并替换**：重复导入同名 PDF / 图片 / 音频时，识别方式、OCR 接口或模型、扫描页范围、文件大小都没变则照旧跳过；有变化时先弹出确认框列出变化项（如「识别页范围扩大：第1-3页 → 第1-5页（新增4、5页）」「识别方式：… → …」），确认后按新参数重新处理并在成功后删除旧文档（失败则旧文档保留；已识别页会重跑，用接口/AI 模型可能再次产生费用）；待入库提示；文档表（名称 / 类型 / 大小 / 分块 / 来源 / 标签 / 入库时间 / 状态）+ 多选加标签 / 去标签 / 删除。
- **检索台**：关键词 → 向量 + BM25 混合检索（dense 向量内积 + BM25 中文二元字组，min-max 融合 + RRF 平手排序），可按来源文件夹限定范围、可选返回条数；结果卡片显示文档、片段号、文件夹、score、正文；「生成回答」把片段交给问答模型并展示回答（未配置时给出配置提示）。
- **设置**：内置向量环境状态与重建索引进度、模型选择（向量 / 问答两栏 + 测试当前向量模型）、**OCR 识别后端**（本地轻量 Windows OCR / 高精度 OCR 接口，含 Base URL、Key、模型名表单并即时生效）、桌面悬浮窗开关、**系统集成**（开机自启开关、关闭窗口时收进托盘开关、桌面快捷方式创建与当前状态）、数据 / 模型目录、关于。

**交互细节与快捷键**（v3.0 界面优化）：

- 全局快捷键：`Ctrl+1~5` 切换 概览 / 待办 / 文件 / 检索台 / 设置，`Ctrl+F` 或 `Ctrl+K` 跳到检索台并聚焦输入框，`Ctrl+N` 新建待办 / 日程，`F5` 刷新当前页（顶栏刷新按钮有忙碌文案）。
- 检索台：输入框带占位提示；空查询时回车给出引导提示（不闪红字）；检索结果关键词高亮（多关键词 / 中文二元切分命中）；命中卡片右上角「复制」按钮（复制正文片段并短暂显示「已复制」）；本次会话内保留最近 6 条检索历史可点击复用；`Enter` 只检索、`Ctrl+Enter` 检索并生成回答、`Esc` 清空输入；空结果 / 无匹配给出可操作的建议；按钮有「检索中… / 生成中…」忙碌文案。
- 文件页：文档列表上方筛选框（按名称 / 类型 / 来源 / 标签即时过滤）并显示「匹配数 / 总数」；筛选无结果、暂无文档、拖拽悬停各有空状态提示；支持把文件 / 文件夹直接拖进窗口导入（拖拽遮罩 + 导入中禁用相关按钮并可取消）；路径 / 标签输入框带占位提示，标签框回车即添加。
- 待办页：待办 / 日程 / 已完成列表为空时显示居中引导文案（含 `Ctrl+N` 提示）；`Ctrl+N` 打开新建对话框。

## 知识库实现（全 C#，进程内）

- **索引**：SQLite（`data\kb.sqlite`，`Microsoft.Data.Sqlite`）四张表：`meta` / `docs` / `chunks` / `embeddings(chunk_id, dim, vec BLOB)`；文档 `docs=25、chunks=2418` 已从旧 `index\kb.db + doc.db` 一次性迁移，并用内置模型重建 512 维向量。
- **向量环境**：`Microsoft.ML.OnnxRuntime` 1.22.1；两种进程内 ONNX 路径：
  - BERT 类（内置 bge-small-zh-v1.5）：自写 WordPiece 分词（vocab 21128 词）+ `input_ids` / `attention_mask` / `token_type_ids`，batch 8，CLS 池化，L2 归一化；模型以 `EmbeddedResource` 编进 exe。
  - Qwen 类（`QwenBpeEmbedder`，如 Qwen3-Embedding-0.6B）：解析 `tokenizer.json` 做 ByteLevel BPE（GPT-2 字节映射 + 合并排名，按 pre_tokenizer 正则切段）+ `input_ids` / `attention_mask` / `position_ids` + 空 KV 缓存张量 + **last-token 池化（含 `<|endoftext|>`）** + L2 归一化；按 token 长度排序分批（batch 4，INTRA-OP 4 线程）；查询侧自动加 `Instruct: …\nQuery:` 指令前缀。按路径加载以支持 `model.onnx_data` 外置权重，fp16 输出也支持。
  - 实测：Qwen3-Embedding-0.6B fp32 在官方示例上得分 0.7646 / 0.1414（与模型卡一致）；仓库里的 `model_quantized.onnx` / `model_int8.onnx`（613 MB）与 `model_q4.onnx`（914 MB）精度明显变差（0.8056/0.2452、0.7744/0.2289、0.7407/0.2350），`model_fp16.onnx`（1.2 GB）精度一致但本机 CPU 更慢，因此选用 fp32。
- **检索**：BM25（中文二元字组 + 英文词，k1=1.5，b=0.75）与内存向量点积（余弦）各自 min-max 归一化后融合（dense 权重 0.9），RRF(k=60) 平手排序，按正文去重。实测单次查询约 10–20 ms，空库/未匹配时自动只用 BM25。
- **解析**：`.pdf`（PdfPig，文本型）、`.docx` / `.xlsx`（DocumentFormat.OpenXml）、`.epub`（VersOne.Epub）、`.md` `.txt` `.html` `.htm` `.csv` `.json` `.log`（自写清洗）。**PDF 类型检测**：导入前逐页统计文本层，判定文本型 / 扫描型 / 混合型——文本页直接抽取；无文本层的页在开启 `OCR 识别` 或 `AI 图片识别` 时用 `Windows.Data.Pdf` 栅格化后逐页识别（文本型 PDF 不受开关影响），可用「扫描页范围」只识别选中的页；**单页识别失败会跳过并继续其余页**（进度条提示失败页，结果返回 `recognized_pages` / `skipped_pages` / `failed_pages` / `note`，全部扫描页失败才整体报错）。未开识别时：整本扫描型 PDF 不再报错，按「仅文件名/格式/页数」入库（`kind=meta`，之后开启识别同名重新导入会自动替换该条目）；混合型只入库文本页，并在结果里写明被跳过的扫描页（`skipped_pages` / `note`）。
- **图片 / 扫描页识别（两种互斥）**：① **AI 图片识别**——由多模态问答模型识别（`ChatVisionOcrEngine`，OpenAI 兼容发 `image_url` data URI / Ollama 发 `messages[].images`），即高精度 API 选项，需在「设置 → 模型」配置支持图片输入的模型；② **OCR 识别**——专用 OCR 引擎，`设置 → OCR 识别` 可选 **本地轻量 · Windows OCR**（`Windows.Media.Ocr`，系统自带、离线零下载，默认）或 **高精度 API**（OpenAI 兼容 `/chat/completions` 视觉协议，填 Base URL / Key / 模型名，如 qwen-vl-ocr、PaddleOCR-VL），配置保存在 `data\models.json` 的 `ocr` 节。二者互斥，同时开启会被拒绝。**ASR** 仍为独立开关，需安装 ASR 能力模块（问答模型接口不支持音频）。`.doc` / `.pptx` 等不支持的格式不再静默丢弃：默认也入库，但**只记录文件名、格式和大小**（正文写明「仅记录文件名和格式，未解析文件内容」，状态列显示「仅文件名/格式」）；自动扫描/监控与这些规则共用同一跳过规则（`node_modules`、`.git`、隐藏目录、`~$` 临时文件、data 目录里的工作台状态文件等）。
- **入库**：切块 512 字 / 重叠 50；全新空库的第一篇文档会直接建立索引标识（无需手动重建）；导入时即计算向量；**同名文档去重与「重新识别并替换」**：按文件名去重（上传入口先判重名再落盘；不同格式同名也按同名处理）。`docs` 表新增 `sig` 列（`ImportSig` JSON，旧库启动自动 `ALTER TABLE` 补列），记录 PDF / 图片 / 音频的入库参数指纹：类型、文件大小、识别方式（OCR / AI 视觉 / 未识别 / 仅文本层）、引擎标识（本地 Windows OCR、`高精度 OCR 接口 + 模型名`、多模态问答模型 ID、ASR 模块）、实际识别成功的扫描页页码。之后同名重新导入时比对计划指纹与旧指纹：**没有变化**（含文本型 PDF 无论是否勾选识别）→ 照旧跳过；**有变化**（页范围扩大/缩小、换识别方式、换 OCR 接口或模型、文件大小变了；旧版无指纹的文档则在开启识别时提示一次）→ 默认不替换，在结果 `conflicts` 里列出 `name / change / old / new` 并计入 `skipped`；带 `replace=true`（界面确认后自动带、`/api/import` 的 `replace`、MCP `kb_import` 的 `replace`、KbTool `--replace`）时按新参数重新处理，**成功后再删除旧文档**（含分块、向量并重建内存索引；失败则保留旧文档），结果 `replaced` 为替换数、条目带 `replaced:true`。扫描型 PDF 的「仅文件名」meta 条目仍保持自动替换（不弹确认）：开识别或文件大小变化时同名重新导入直接替换。有页识别失败时指纹只记录成功页，之后同参数重导会因「新增未识别页」提示补跑。
- **自动监控**：开启后定时扫描 `data\` 下新出现的受支持文件并入库（`data\uploads\` 里的上传文件也算）。

## 数据 & 与旧待办软件的关系

- `data\todos.json`：任务与回收站数据（JSON 格式与旧版待办软件兼容，首次启动自动创建；旧数据可直接拷入沿用）。
- 悬浮便签界面状态沿用旧版 `ui.json` 格式（`data\ui.json`）。
- 保留 **AI 投递箱接口**：向 `data\inbox.json` 写操作数组，工作台里悬浮窗进程内的 `Inbox` 检测器会在 1 秒内执行（格式见 `data\inbox.schema.json` / `data\inbox.example.json`）；`data\inbox.result.json` 是回执，`data\api.log` 是流水。
- `data\native.json`：`{"sticky": true}` 控制启动时是否弹悬浮窗（默认 true），`tray_close` 控制关闭主窗口是否收进托盘。
- `app.py` `server.py` `kb.py` `todos.py` `widget_win.py` `lib\` `web\` 等旧 Python 版仅作历史参考保留，**工作台运行不依赖它们**。

## 外部 Agent 接入（MCP / 本机回环 HTTP）

工作台启动后会在 `data\api.json` 生成 `{"app":"workbench","pid":…,"port":…,"token":"…"}`（只绑 `127.0.0.1` 随机端口 + 随机 token，进程退出时删除该文件）。所有知识库与待办读写都回到 GUI 进程（模型与数据的唯一所有者），外部不直接碰 SQLite / todos.json。

- **MCP 适配器**：`dist\workbench-mcp.exe`（独立 .NET 8 单文件，约 11.5 MB，不加载模型、不读写数据库）。`--root D:\workbench` 指定工作台根目录；`--check` 打印接口健康状态。端口和 token 每次调用时从 `data\api.json` 重读，GUI 重启后无需重启适配器。
- **暴露的工具（7 个）**：`kb_search`（检索片段）、`kb_ask`（检索 + 生成带引用回答）、`kb_import`（导入文件/文件夹；`ocr` / `vision` 互斥开关，`asr` 独立，`pages` 为扫描页范围（如 `1-3,5` / `前3页`），`index_other` 控制其他格式是否只记文件名/格式入库，`replace` 控制同名文档参数变化时是否直接重新识别替换——默认 false 时在结果 `conflicts` 返回变化项，确认后带 `replace=true` 再调一次）、`kb_status`、`kb_docs`、`todo_list`、`todo_apply`（与 `inbox.json` 同一套 `add/done/update/del`，经 UI 线程执行并实时刷新界面）。
- **客户端配置（已写入本机）**：
  - WorkBuddy：`C:\Users\<用户名>\.workbuddy\mcp.json` 的 `mcpServers.workbench` → `command: D:\workbench\dist\workbench-mcp.exe`、`args: ["--root","D:\\workbench"]`（路径替换为你的工作台目录）；写完后需在「连接器管理」页对该连接器点“信任”才会加载。
  - DeepSeek Harness：`C:\Users\<用户名>\.dsh\profiles\desktop\cordis.patch.yml` 的 `- insert:` 列表新增 `workbench-mcp`（`name: '@deepseek-ai/dsh-mcp-client'`、`serverName: workbench`、`transport: stdio`、同样的 command/args）；完全退出 DSH 再启动生效。
- **前提**：GUI 必须正在运行；否则工具返回“本地 AI 工作台没在运行：找不到 …\data\api.json”。
- **回环 HTTP 路由**（脚本直连时用，均需 `Authorization: Bearer <token>`）：`GET /api/health`、`GET /api/status`、`GET /api/docs`、`GET /api/folders`、`GET /api/tags`、`GET /api/search?q=&top=&folder=`、`POST /api/ask {q,top,folder}`、`POST /api/import {paths,ocr,vision,asr,index_other}`（`ocr` 与 `vision` 互斥，同时为 true 返回 400）、`GET /api/todos`、`POST /api/todos {ops:[…]}`。

## 目录结构

```
D:\workbench\
├── dist\本地AI工作台.exe     发布版（自包含单文件，约 99 MB，直接双击运行）
├── dist\workbench-mcp.exe    外部 Agent 用的 MCP stdio 适配器（独立单文件，约 11.5 MB，转发到 GUI 回环 HTTP）
├── native\Workbench\         WPF 源码（.NET 8）
│   ├── App.xaml(.cs)         单实例、共享 TodoStore、悬浮窗开关、退出时释放 LocalKb
│   ├── MainWindow.xaml(.cs)  主窗口外壳：侧栏导航 + 顶栏状态灯 + 页面宿主
│   ├── Views\                概览 / 待办·日程 / 文件 / 检索台 / 设置
│   ├── Sticky\               StickyWindow（原便签）、Placement（多屏/吸附）、TrayIcon（零依赖托盘，由 App 统一创建并挂到主窗口）
│   ├── Windows\TaskEditWindow 新建/编辑任务对话框
│   └── Core\
│       ├── Kb\LocalKb.cs     进程内知识库核心：建库/迁移/入库/检索/问答/重建/监控/模型发现
│       ├── SystemIntegration.cs 开机自启（HKCU Run）、桌面快捷方式（WScript.Shell）、托盘关闭行为配置
│       ├── Kb\KbEmbedding.cs ONNX 推理、内置/本地 ONNX/Ollama/OpenAI 向量与问答提供者
│       ├── Kb\KbText.cs      分词、切块、PDF/DOCX/XLSX/EPUB/HTML 解析、PDF 类型检测（AnalyzePdf）
│       ├── Kb\KbOcr.cs       本地 Windows OCR（Windows.Media.Ocr）、高精度 OCR 接口（OcrApiEngine）、扫描 PDF 栅格化（Windows.Data.Pdf）
│       ├── Kb\KbImportSig.cs 入库参数指纹（识别方式 / 引擎 / 扫描页 / 文件大小）及同名重新导入变化比较
│       ├── Kb\KbBm25.cs      BM25 索引
│       ├── Kb\KbConfig.cs    models.json 配置模型
│       ├── LocalApiServer.cs 本机回环 HTTP 端点（127.0.0.1 随机端口 + token，路由到 Api / Inbox）
│       ├── Api.cs            界面层调用的 DTO 与转发（全部走 LocalKb.Instance）
│       ├── Paths.cs          根目录/数据/模型路径探测
│       └── Models\ TodoStore、Inbox（todos.json 格式不变）
├── native\Workbench.Mcp\     MCP stdio 适配器源码（独立工程，无第三方依赖，发布为 dist\workbench-mcp.exe）
├── native\KbTool\            命令行验证工具（status/docs/search/ask/import/rebuild/config/discover/test-embed/onnx-info/embed-vec/tok/bench-chunks）
├── models\bge-small-zh-v1.5\ 内嵌模型源文件：model.onnx（int8 量化，24 MB）+ vocab.txt + config.json
├── models\qwen3-embedding-0.6b\  外部 Qwen 类模型：model.onnx + model.onnx_data（2.4 GB，fp32）+ tokenizer.json + meta.json
├── backup\                    切换向量模型前的备份：kb.sqlite.bge-20261218.bak / models.json.bge-20261218.bak
├── data\                     业务数据：kb.sqlite / uploads / todos.json / ui.json / native.json / models.json / inbox…
├── index\ logs\ assets\ packaging\   旧数据与历史文件（不再使用）
├── app.py server.py kb.py todos.py widget_win.py lib\ web\ requirements.txt   旧 Python 版（保留备用）
└── README.md  THIRD_PARTY_NOTICES.md
```

## 开发与调试

- 技术：C# 12 / WPF / .NET 8（`net8.0-windows10.0.19041.0`，含 Windows SDK 投影：`Windows.Media.Ocr` 本地 OCR 与 `Windows.Data.Pdf` 扫描 PDF 栅格化；KbTool 同目标框架）；NuGet：Microsoft.Data.Sqlite 8.0.34、Microsoft.ML.OnnxRuntime 1.22.1、PdfPig 0.1.16、DocumentFormat.OpenXml 3.3.0、VersOne.Epub 3.3.6、System.Text.Encoding.CodePages 8.0.0（Windows SDK 投影由 `Microsoft.Windows.SDK.NET.Ref` 在首次还原时自动下载）。
- 工作台根目录探测：`WB_ROOT` → exe 所在目录（含 `data\native.json|kb.sqlite|todos.json` 或 `models\`）→ 逐级向上 8 层 → 兜底为 exe 所在目录。
- 命令行验证（不必开界面）：

```bat
set WB_ROOT=D:\workbench
cd /d D:\workbench\native\KbTool
dotnet run -c Debug -- status
dotnet run -c Debug -- search "四六级 考生须知" 3
dotnet run -c Debug -- rebuild
```

- KbTool 与 Workbench 共享同一份 `Core\Kb\*.cs` 源码并且同样内嵌模型，改完代码两边一起重新编译即可。

## 验证记录（v3.0 实测）

- 真实库（`D:\workbench`）：`docs=25 chunks=2418 embedDim=512 indexMatched=True`；7 组查询均命中合理片段，单次查询约 10–20 ms；重建 2418 块约 49 s。
- 隔离新库（`WB_ROOT` 指向空目录）：首次启动自动建库（空库提示「就绪 · 512 维（空库）」）→ 导入 `.md/.html/.csv/.docx/.xlsx/.epub` 与 19 MB PDF（723 块）整目录 7 篇共 729 块约 20 s，第一篇即建立索引、状态直接「索引已匹配 · 512 维」；未配问答模型时「生成回答」返回提示 + 5 条检索片段。
- 界面（Debug 与发布版均在真实桌面 175% 缩放下截图核对）：概览 / 待办 / 文件 / 检索台 / 设置五页渲染正常；设置页「测试当前向量模型」返回「512 维」；切「仅 BM25」应用 → 顶栏变「仅 BM25」、重建按钮禁用、BM25 检索可用 → 切回内置模型无痛恢复；点击「重建向量索引」进度条推进（729 块 13.6 s）并提示完成；「生成回答」卡片正常。
- 自选模型路径（本地模拟服务 127.0.0.1:18080 验证）：OpenAI 兼容问答返回并携带 Bearer Key；OpenAI 兼容向量接口（16 维）切换后状态提示「需重建索引（索引还是 内置 …）」且 BM25 兜底 → 重建后「索引已匹配 · 16 维」；`models\my-bge` 自备 ONNX 模型被 `discover` 识别，切换重建 15 s 后 512 维正常检索。
- 发布版单文件 exe（92,536,091 字节）：在 `dist\` 用真实数据启动正常（25 篇 / 2418 块 / 512 维），检索可用；拷贝到全新空目录启动自动生成 `data\kb.sqlite`、`models.json`、`todos.json`、`uploads\` 并显示空库状态。
- Qwen3-Embedding-0.6B ONNX 路径实测（2026-12-18）：官方示例查询-文档相似度 fp32 得 0.7646 / 0.1414（与模型卡一致），fp16 0.7646 / 0.1412；int8/q4 量化版均有损故弃用。真实库 `models\qwen3-embedding-0.6b`（fp32 2.4 GB）切换后重建 2418 块耗时 **1203.9 s**（batch 4、4 线程，约 0.5 s/块），`embed_key=onnx:d:/workbench/models/qwen3-embedding-0.6b:1024`、`embed_dim=1024`、`索引已匹配 · 1024 维`；检索「时空克里金插值 预测误差」「四六级 考生须知」「线性代数 考试大纲」等命中准确、单次查询约 95–120 ms。发布版界面截图核对概览 / 设置页：向量模型显示「Qwen3-Embedding-0.6B（fp32）· 1024 维」，索引状态「已匹配 · 1024 维」，Ollama 探测与自备 ONNX 模型发现均正常；切换前 bge 数据备份在 `backup\`。

- 外部 Agent 接入实测（2026-12-18，隔离根目录 `WB_ROOT=_apitest`、内置 bge、不碰真实库）：发布版启动生成 `data\api.json`（随机端口 + token）；无 token 请求返回 401；`/api/health`、`/api/status`、`/api/todos`（GET/POST）正常；`workbench-mcp.exe`（裁剪单文件 11,473,962 字节）经 MCP stdio 完成 `initialize`（协议版本回显）→ `tools/list`（7 个工具）→ `kb_status` / `kb_import`（笔记.txt→1 块）/ `kb_search`（命中）/ `kb_docs` / `todo_list` / `todo_apply`（add 日程 + done 改 UI 待办，2 条成功）/ `kb_ask`（无问答模型时返回提示 + 引用）。测试目录已清理。
- 图片识别两开关 / PDF 检测 / 元数据条目实测（2026-12-18，隔离根目录 `WB_ROOT=_kbtest`，KbTool）：文件夹导入 md/txt/json 正常入库，`.pptx/.rar/.xyz` 生成 `meta_only=1` 条目（正文「文件名/格式/大小/说明：仅记录文件名和格式，未解析文件内容」）且可被检索命中，图片在未选识别方式时计入 `skipped_images`；`--ocr --vision` 同时开启被拒绝（「「OCR 识别」与「AI 图片识别」互斥」）；本地 Windows OCR 成功识别 PNG（`kind=ocr`）；自建文本型 PDF 判定为文本型直接抽取（`kind=doc`），仅含图片的扫描型 PDF 未开开关时返回「检测为扫描型 PDF（1 页均无文本层）：请勾选…」，开 `--ocr` 后走 `Windows.Data.Pdf` 栅格化 + Windows OCR 入库成功；把 `models.json` 的 `ocr` 切为 api 并用本地模拟 `/v1/chat/completions` 验证高精度 OCR 接口（带 Key、model=mock-ocr、含 image_url）与 AI 图片识别（复用问答模型 mock-vl、`kind=ai`）均入库为 MOCK 文本。
- 扫描 PDF 页范围 / 未识别降级 / 单页失败跳过 / 替换实测（2026-12-18 晚，隔离根目录 `WB_ROOT=_kbtest2`，KbTool，内置 bge 512 维）：3 页扫描 PDF 未开开关导入 → `kind=meta`、`pdf=scanned`、`pages=3`、`skipped_pages=[1,2,3]`、`scanned_meta=1`，不再报错；同文件再导（未开识别）→ `skipped=1`；`--ocr --pages 1` 重新导入 → 旧 meta 条目被同一事务替换（库中只剩 1 条非 meta 文档，无孤儿 chunks/embeddings），`recognized_pages=[1]`、`skipped_pages=[2,3]`，索引 `indexMatched=True`、检索命中；已是正式文档后再导（即使 `--ocr` 全量）→ `skipped=1` 不重复计费；4 页扫描 PDF（第 3 页空白）`--ocr` 全量 → 第 3 页失败被跳过（进度提示「第 3 页识别失败（未识别出文字），跳过并继续其余页」），`recognized_pages=[1,2,4]`、`failed_pages=[3]`、`note` 含失败原因；`--ocr --pages 1-2,4` → `recognized_pages=[1,2,4]`、`skipped_pages=[3]`；非法范围 `--pages abc` / 越界 `--pages 99` → 失败明细给出可读原因；混合型（文本页 + 扫描页）未开识别 → `kind=doc`、`pdf=mixed`、`skipped_pages=[2]`，文本页正常检索；测试目录 `_kbtest2` 测完清理。
- 同名「重新识别并替换」实测（2026-12-18 23:xx，隔离根目录 `WB_ROOT=_kbtest3`，KbTool + 反射调用 `UploadAsync` 的临时控制台，内置 bge、`ocr.mode=api` 指向本地 mock `/v1/chat/completions`）：文本型 PDF 导两次（第二次带 `--ocr --pages 1-2`）→ 仍 `skipped=1`、无 conflict（文本页不受识别开关影响）；混合型先不开识别入库（`skipped_pages=[2]`）→ 再 `--ocr` 返回 `conflicts[{change:"识别方式：未识别扫描页（仅入库文本页） → 高精度 OCR 接口（mock-ocr） · 全部扫描页（1 页）"}]`、`skipped=1`、旧文档未动 → `--ocr --replace` → `replaced=1`、`recognized_pages=[2]`，库里仍 1 篇；3 页扫描 PDF 不开识别 → `kind=meta` → `--ocr` 自动替换（meta 路径，无 conflict）→ 再导 `skipped=1`；5 页扫描 PDF `--ocr --pages 前3页` → 再 `--ocr` 全量 → `change:"识别页范围扩大：第1-3页 → 第1-5页（新增4、5页）"` → `--replace` → `recognized_pages=[1,2,3,4,5]`、`replaced=1`；把 `ocr.model` 改为 `mock-ocr2` 后导 3 页扫描 PDF → `change:"识别方式：高精度 OCR 接口（mock-ocr） · 全部扫描页（3 页） → 高精度 OCR 接口（mock-ocr2） · 全部扫描页（3 页）"` → `--replace` 成功；图片 `img1.bmp --ocr` 首次入库、再导 `skipped=1`、把模型改为 `mock-ocr3` 后 → `conflicts` 提示换引擎 → `--replace` → `replaced=1`；`UploadAsync` 路径：同引擎 upload → `skipped:true`；换模型后 upload → `{skipped:true, conflict:true, change:"识别方式：… → …"}`；带 `ReplaceOnChange=true` → `{replaced:true}`，uploads 目录覆盖同名文件、不产生 `(1)` 副本，docs 数不变；上传新文件正常复制；全流程后 `docs=6 chunks=6 embeddings=6`，孤儿 chunks / embeddings = 0；测试目录 `_kbtest3` / `_kbtest3_src` 已清理。真实库启动后 `docs.sig` 列自动补齐（25 篇 / 2418 块 / 0 孤儿，旧文档 `sig=''`）；发布体积 `本地AI工作台.exe` 98,899,802 字节、`workbench-mcp.exe` 11,474,778 字节。

- 界面交互优化实测（2026-12-18 23:xx，Debug 与发布版均在真实桌面截图核对，隔离根目录 `WB_ROOT=_uitest` 拷贝真实库、`_uitest_empty` 空库）：检索台空状态 / 空查询引导 / 关键词高亮 / 「复制」按钮（显示「已复制 ✓」）正常；文件页筛选框输入 `pdf` 即时过滤、无匹配时显示空状态；待办页空状态文案正常；全局 `Ctrl+1~5`、`Ctrl+F` 聚焦检索框、`Ctrl+N` 打开新建对话框均生效；空库与真实库两种数据下五页渲染正常；发布版 `dist\本地AI工作台.exe` 98,907,911 字节，隔离目录启动后 `/api/health` 返回 `ok:true`，检索台实测检索命中。测试目录已清理。

- 二次启动唤起实测（2026-12-19 00:1x，发布版 `dist\本地AI工作台.exe` 98,910,821 字节，隔离根目录 `WB_ROOT=_reltest`）：主窗口可见 → 对主窗口发 `WM_CLOSE` 收进托盘（窗口隐藏、进程存活、`/api/health` 正常）→ 普通二次启动（不带 `--minimized`）约 3 秒内退出且主窗口恢复可见 → 再收进托盘后用 `--minimized` 二次启动 → 新进程退出、主窗口保持隐藏（自启重复触发不弹窗）。实现：命名互斥量 `LocalAIWorkbench_Native_v2` + 命名事件 `LocalAIWorkbench_Native_v2_Show`（新进程 `Set()` 后退出，主实例线程池等待 → Dispatcher 调 `ShowFromTray()`）。同轮修复：设置页「开机自启」提示改读 `Workbench` 启动项值（原读错为 `LocalAIWorkbench`，导致括号内命令行为空）。测试目录已清理。
- 托盘 / 开机自启 / 桌面快捷方式实测（2026-12-18 深夜，发布版 `dist\本地AI工作台.exe` 98,910,892 字节）：临时控制台调用 `SystemIntegration` 验证桌面快捷方式创建与目标指向、开机自启注册/清除（`"…exe" --minimized`）、`native.json` 的 `tray_close` 默认值与读写互不覆盖；发布版对主窗口发 `WM_CLOSE` → 主窗口隐藏、进程存活、待办悬浮窗不受影响；向主窗口投递托盘回调消息（`WorkbenchTrayMsg` + `WM_LBUTTONUP`）→ 主窗口恢复可见；以 `--minimized` 启动 → 主窗口不可见仅托盘存在、悬浮窗正常显示、点托盘恢复、再点关闭仍收进托盘；`workbench-mcp --check` 健康；桌面已生成 `本地 AI 工作台.lnk`（目标 `D:\workbench\dist\本地AI工作台.exe`，起始位置 `D:\workbench\dist`），当前用户启动项 `Workbench` 已写入；临时测试目录已清理。

## 已知限制

- 图片 / 扫描型 PDF：导入时在「AI 图片识别」与「OCR 识别」中二选一（互斥）。AI 图片识别需配置支持图片输入（视觉）的多模态问答模型，是通用视觉模型，密集表格 / 手写质量不如专用 OCR；OCR 识别默认用系统自带 Windows OCR（离线零下载，适合清晰印刷体，密集表格/手写一般），可在「设置 → OCR 识别」切换为高精度 OCR 接口（OpenAI 兼容，需联网并按服务商计费）。两者都未开启时图片会被跳过并在结果里说明；扫描型 PDF 不报错，按「仅文件名/格式/页数」入库，之后开启识别并重新导入同名文件会自动替换为识别正文。音频：打开 ASR 开关并安装 ASR 能力模块（问答模型接口不支持音频）。`.doc`、`.pptx` 等不支持的格式默认也会入库，但只记录文件名、格式和大小（不解析内容，状态列显示「仅文件名/格式」）；想检索其正文请先另存为 `.docx` / `.pdf` / `.txt`。
- Windows OCR 与扫描 PDF 栅格化依赖 `net8.0-windows10.0.19041.0`（WinRT 投影，发布后 exe 体积增加约 25–30 MB）；系统缺少中文 OCR 语言包时会提示改用高精度 OCR 接口。
- Qwen3-Embedding-0.6B（fp32）外部模型约 2.4 GB 磁盘、运行时内存约 3 GB；它是唯一能保证与官方一致的导出（量化版实测有损）。重建 2418 块约需二十多分钟，单次查询向量化约 0.6–0.9 s（检索总耗时仍在 1 秒内）；启动时加载模型约 2 s。想快/省内存可在设置页一键切回内置 bge（需重建，49 秒）。
- 向量检索结果全部放内存（2418 块 512 维约 5 MB，Qwen 1024 维约 10 MB）；十万级以上分块需要另加 ANN 索引。
- 重建索引期间如同时增删文档会提示「重建期间文档发生变化，请重试」（入库与重建共用写锁，正常操作不会触发）。
- 旧 Python 版的历史问题（doc.db/faiss 非原子写入等）与原生版无关，原生版使用 SQLite 事务。
