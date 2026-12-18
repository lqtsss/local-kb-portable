using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

// 模块化组装的能力契约层：宿主只依赖本文件的接口与 DTO，
// 具体能力（OCR / ASR / 抽取器 / 向量 / 问答）由内置模块或外部 sidecar 模块实现。
// 契约版本变更时递增 ContractVersion.Current，并在 README 说明兼容范围。
namespace Workbench.Contracts
{
    public static class ContractVersion
    {
        public const int Current = 1;
    }

    /// <summary>长耗时任务的进度回调载荷（抽取 / OCR / ASR / 向量重建共用）。</summary>
    public sealed class ProgressInfo
    {
        public double Fraction { get; set; }
        public string Stage { get; set; } = "";
        public override string ToString() => string.IsNullOrEmpty(Stage) ? $"{Fraction:P0}" : $"{Stage} {Fraction:P0}";
    }

    /// <summary>内容定位：让块级文本能回到原页 / 原音 / 原表，而不是只留下一段纯文本。</summary>
    public sealed class SourceLocator
    {
        /// <summary>PDF / 图片页码，从 1 起。</summary>
        public int? Page { get; set; }
        /// <summary>音频 / 视频起止时间（毫秒）。</summary>
        public double? StartMs { get; set; }
        public double? EndMs { get; set; }
        /// <summary>归一化坐标 [x0, y0, x1, y1]，相对页面，取值 0..1。</summary>
        public double[] BBox { get; set; }
        /// <summary>章节路径 / 表格行号 / 标题层级等文本内定位。</summary>
        public string Section { get; set; }
    }

    /// <summary>抽取或识别的统一文本块。</summary>
    public sealed class ContentBlock
    {
        public string Text { get; set; } = "";
        /// <summary>text | table | image | audio</summary>
        public string Kind { get; set; } = "text";
        public SourceLocator Locator { get; set; }
        public double? Confidence { get; set; }
    }

    public sealed class ExtractRequest
    {
        public string FilePath { get; set; } = "";
        /// <summary>小写、不带点的扩展名。</summary>
        public string Ext { get; set; } = "";
        /// <summary>内存中的文件内容；为空时实现应流式读取 FilePath。</summary>
        public byte[] Data { get; set; }
        /// <summary>为 true 时允许在文本层为空（扫描件）时由管线回退到 OCR 模块。</summary>
        public bool AllowOcrFallback { get; set; } = true;
        /// <summary>可选元数据（来源、原始名等），实现不应依赖其中的固定键。</summary>
        public Dictionary<string, string> Meta { get; set; }
    }

    public sealed class ExtractResult
    {
        public List<ContentBlock> Blocks { get; set; } = new();
        /// <summary>文本层为空或过少，建议管线转交 OCR 模块。</summary>
        public bool NeedsOcr { get; set; }
        public string Error { get; set; }
        public bool Ok => string.IsNullOrEmpty(Error);
        public override string ToString() => Ok ? $"{Blocks.Count} blocks" : Error;
    }

    /// <summary>文本抽取能力：文件 → 带定位信息的文本块。内置抽取器（md/txt/pdf/docx/xlsx/epub/csv/json）即实现此接口。</summary>
    public interface IExtractor
    {
        string Id { get; }
        string DisplayName { get; }
        /// <summary>支持的扩展名（小写、不带点）。</summary>
        IReadOnlyList<string> Extensions { get; }
        bool CanHandle(string ext);
        Task<ExtractResult> ExtractAsync(ExtractRequest request, IProgress<ProgressInfo> progress, CancellationToken ct);
    }

    public static class OcrCategories
    {
        /// <summary>AI 图片识别：把图片交给多模态问答模型识别文字（高精度 API 选项，需配置支持图片输入的问答模型）。</summary>
        public const string AiVision = "ai";
        /// <summary>专用 OCR：本地 Windows OCR（轻量离线）或设置中的高精度 OCR 接口。</summary>
        public const string Ocr = "ocr";
    }

    public sealed class OcrRequest
    {
        /// <summary>图片文件路径（png/jpg/jpeg/webp/bmp/gif/tiff）；若走扫描 PDF 由模块自行栅格化，本字段留空而填 PdfPath。</summary>
        public string FilePath { get; set; }
        /// <summary>内存中的图片字节（如扫描 PDF 已栅格化的页面 PNG）；优先于 FilePath。</summary>
        public byte[] Data { get; set; }
        /// <summary>Data 的 MIME 类型，如 image/png。</summary>
        public string Mime { get; set; } = "image/png";
        /// <summary>扫描版 PDF 原路径；页范围由 PageFrom / PageTo 指定（从 1 起，含端点）。</summary>
        public string PdfPath { get; set; }
        public int? PageFrom { get; set; }
        public int? PageTo { get; set; }
        /// <summary>语言提示，如 "zh+en"。</summary>
        public string Language { get; set; } = "zh+en";
    }

    public sealed class OcrResult
    {
        public List<ContentBlock> Blocks { get; set; } = new();
        public string Error { get; set; }
        public bool Ok => string.IsNullOrEmpty(Error);
        public override string ToString() => Ok ? $"{Blocks.Count} blocks" : Error;
    }

    /// <summary>OCR 能力：图片或扫描 PDF 页 → 文本块（含页号与归一化坐标）。</summary>
    public interface IOcrEngine
    {
        string Id { get; }
        string DisplayName { get; }
        /// <summary>OcrCategories：ai = AI 图片识别（多模态问答模型）；ocr = 专用 OCR（本地或高精度接口）。</summary>
        string Category { get; }
        /// <summary>支持 "pdf" 或图片扩展名（小写、不带点）。</summary>
        bool Supports(string ext);
        Task<OcrResult> RecognizeAsync(OcrRequest request, IProgress<ProgressInfo> progress, CancellationToken ct);
    }

    public sealed class TranscribeRequest
    {
        public string FilePath { get; set; } = "";
        /// <summary>"auto" | "zh" | "en" 等。</summary>
        public string Language { get; set; } = "auto";
        /// <summary>是否返回逐字时间戳（若模块支持）。</summary>
        public bool WordTimestamps { get; set; }
        /// <summary>可选热词 / 上下文提示。</summary>
        public string Prompt { get; set; }
    }

    public sealed class TranscriptSegment
    {
        public double StartMs { get; set; }
        public double EndMs { get; set; }
        public string Text { get; set; } = "";
        public double? Confidence { get; set; }
        /// <summary>流式识别中：false 表示阶段性结果，true 表示该段已定稿。</summary>
        public bool IsFinal { get; set; } = true;
    }

    public sealed class TranscribeResult
    {
        public List<TranscriptSegment> Segments { get; set; } = new();
        /// <summary>识别出的语言（auto 模式下由模块填写）。</summary>
        public string Language { get; set; }
        public double DurationMs { get; set; }
        public string Error { get; set; }
        public bool Ok => string.IsNullOrEmpty(Error);
        public override string ToString() => Ok ? $"{Segments.Count} segments" : Error;
    }

    /// <summary>ASR 能力：音频/视频 → 带起止时间的分段文本。</summary>
    public interface ITranscriber
    {
        string Id { get; }
        string DisplayName { get; }
        /// <summary>支持的扩展名（小写、不带点），如 wav / mp3 / m4a / flac / ogg / mp4 / mkv。</summary>
        IReadOnlyList<string> Extensions { get; }
        bool CanHandle(string ext);
        /// <summary>partial 用于流式/边识别边出字，进度用 progress；单次调用应可取消。</summary>
        Task<TranscribeResult> TranscribeAsync(TranscribeRequest request, IProgress<TranscriptSegment> partial, IProgress<ProgressInfo> progress, CancellationToken ct);
    }

    /// <summary>导入时的能力开关：默认全关，不勾选时图片 / 音频直接跳过，只有开启且已安装对应能力模块才会处理。</summary>
    public sealed class ImportOptions
    {
        /// <summary>对图片 / 扫描型 PDF 启用 OCR 识别（本地 Windows OCR 或设置里的高精度 OCR 接口）。与 UseAiVision 互斥。</summary>
        public bool UseOcr { get; set; }
        /// <summary>对图片 / 扫描型 PDF 启用 AI 图片识别（多模态问答模型）。与 UseOcr 互斥。</summary>
        public bool UseAiVision { get; set; }
        /// <summary>对音频 / 视频启用 ASR 转写（需要已注册 ITranscriber）。</summary>
        public bool UseAsr { get; set; }
        /// <summary>其他不支持的格式也入库，但只记录文件名、格式与大小（不解析内容）。默认开启。</summary>
        public bool IndexOtherFiles { get; set; } = true;
        /// <summary>扫描页范围（仅 PDF 且开启识别时生效）：留空=全部扫描页；支持 "1-3,5,8-" 或 "前3页"。文本型 PDF 不受影响。</summary>
        public string ScanPages { get; set; } = "";
        /// <summary>
        /// 同名文档重新导入时：若识别方式 / 引擎 / 扫描页范围 / 文件大小有变化，false（默认）时不替换，只在结果 conflicts 里列出等确认；
        /// true 时按新参数重新处理后删除旧文档。参数没变仍按原规则跳过。
        /// </summary>
        public bool ReplaceOnChange { get; set; }
    }

    /// <summary>能力注册表：宿主只从这里按能力类型/ID 取实现；具体实现来自内置模块或 sidecar 模块。</summary>
    public interface ICapabilityRegistry
    {
        /// <summary>该能力类型下所有可用实现（按模块注册顺序）。</summary>
        IReadOnlyList<T> All<T>() where T : class;
        /// <summary>按 ID 取实现；找不到返回 null。</summary>
        T Find<T>(string id) where T : class;
        /// <summary>注册一个能力实现；moduleId 用于错误提示与配置隔离。</summary>
        void Register<T>(string moduleId, T capability) where T : class;
        /// <summary>按扩展名找第一个能处理的实现。</summary>
        IExtractor FindExtractor(string ext);
        /// <summary>按扩展名找 OCR 引擎；category 为空时任意，否则只找该类别（OcrCategories）。</summary>
        IOcrEngine FindOcr(string ext, string category = null);
        /// <summary>按扩展名找第一个能处理的转写器。</summary>
        ITranscriber FindTranscriber(string ext);
    }
}
