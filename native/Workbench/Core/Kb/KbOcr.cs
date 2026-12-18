using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;
using Workbench.Contracts;

namespace Workbench
{
    /// <summary>OCR 输入图片的读取小工具：优先内存字节（扫描 PDF 栅格化页），否则读文件。</summary>
    internal static class OcrImageBytes
    {
        public static async Task<byte[]> LoadAsync(OcrRequest req, CancellationToken ct)
        {
            if (req == null) return null;
            if (req.Data != null && req.Data.Length > 0) return req.Data;
            if (!string.IsNullOrWhiteSpace(req.FilePath) && File.Exists(req.FilePath))
                return await File.ReadAllBytesAsync(req.FilePath, ct).ConfigureAwait(false);
            return null;
        }

        public static string MimeOf(string ext)
        {
            ext = KbExtractor.NormalizeExt(ext);
            return ext switch
            {
                "jpg" or "jpeg" => "image/jpeg",
                "webp" => "image/webp",
                "bmp" => "image/bmp",
                "gif" => "image/gif",
                "tif" or "tiff" => "image/tiff",
                _ => "image/png",
            };
        }
    }

    /// <summary>扫描型 PDF 页面栅格化（Windows.Data.Pdf → PNG 字节），供 OCR / AI 图片识别共用。</summary>
    public static class PdfRasterizer
    {
        public static async Task<byte[]> RenderPagePngAsync(string pdfPath, int pageIndex, int width, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(pdfPath) || !File.Exists(pdfPath))
                throw new InvalidOperationException("PDF 原文件不存在，无法栅格化：" + pdfPath);
            var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(pdfPath));
            var doc = await Windows.Data.Pdf.PdfDocument.LoadFromFileAsync(file);
            if (pageIndex < 0 || pageIndex >= doc.PageCount)
                throw new InvalidOperationException($"PDF 页码超出范围：第 {pageIndex + 1} 页 / 共 {doc.PageCount} 页");
            using var page = doc.GetPage((uint)pageIndex);
            using var ras = new InMemoryRandomAccessStream();
            var options = new Windows.Data.Pdf.PdfPageRenderOptions { DestinationWidth = (uint)Math.Max(300, width) };
            await page.RenderToStreamAsync(ras, options);
            ras.Seek(0);
            var dec = await BitmapDecoder.CreateAsync(ras);
            using var sb = await dec.GetSoftwareBitmapAsync();
            using var outRas = new InMemoryRandomAccessStream();
            var enc = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outRas);
            enc.SetSoftwareBitmap(sb);
            await enc.FlushAsync();
            outRas.Seek(0);
            uint size = (uint)outRas.Size;
            var buf = new byte[size];
            using (var input = outRas.GetInputStreamAt(0))
            using (var reader = new DataReader(input))
            {
                await reader.LoadAsync(size);
                reader.ReadBytes(buf);
            }
            return buf;
        }
    }

    /// <summary>
    /// 本地轻量 OCR：Windows 自带的 Windows.Media.Ocr（离线、零下载、无需额外模型）。
    /// 适合清晰印刷体 / 截图 / 扫描件正文；密集表格、手写质量一般，可在设置里改用高精度 OCR 接口。
    /// </summary>
    public sealed class WindowsOcrEngine : IOcrEngine
    {
        public const string EngineId = "ocr-local";
        public string Id => EngineId;
        public string DisplayName => "本地 Windows OCR";
        public string Category => OcrCategories.Ocr;

        public bool Supports(string ext) => KbExtractor.ImageExt.Contains(KbExtractor.NormalizeExt(ext));

        public async Task<OcrResult> RecognizeAsync(OcrRequest request, IProgress<ProgressInfo> progress, CancellationToken ct)
        {
            try
            {
                var engine = CreateEngine();
                if (engine == null)
                    return new OcrResult { Error = "未找到可用的 Windows OCR 语言包（需要中文或英文 OCR 组件）；可在「设置 → OCR 识别」改用高精度 OCR 接口" };
                ct.ThrowIfCancellationRequested();
                progress?.Report(new ProgressInfo { Fraction = 0.2, Stage = "Windows OCR 识别" });
                var bytes = await OcrImageBytes.LoadAsync(request, ct).ConfigureAwait(false);
                if (bytes == null || bytes.Length == 0) return new OcrResult { Error = "未提供图片" };
                var text = await RecognizeBytesAsync(engine, bytes).ConfigureAwait(false);
                text = (text ?? "").Trim();
                if (text.Length == 0) return new OcrResult { Error = "未识别出文字" };
                progress?.Report(new ProgressInfo { Fraction = 1, Stage = "完成" });
                return new OcrResult
                {
                    Blocks = new List<ContentBlock>
                    {
                        new ContentBlock { Text = text, Kind = "text", Locator = new SourceLocator { Page = request?.PageFrom ?? 1 } },
                    },
                };
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return new OcrResult { Error = ex.Message };
            }
        }

        static Windows.Media.Ocr.OcrEngine CreateEngine()
        {
            try
            {
                foreach (var tag in new[] { "zh-Hans", "zh-CN", "zh-Hant", "en-US" })
                {
                    var lang = new Windows.Globalization.Language(tag);
                    if (Windows.Media.Ocr.OcrEngine.IsLanguageSupported(lang))
                    {
                        var e = Windows.Media.Ocr.OcrEngine.TryCreateFromLanguage(lang);
                        if (e != null) return e;
                    }
                }
                return Windows.Media.Ocr.OcrEngine.TryCreateFromUserProfileLanguages();
            }
            catch { return null; }
        }

        static async Task<string> RecognizeBytesAsync(Windows.Media.Ocr.OcrEngine engine, byte[] bytes)
        {
            using var ras = new InMemoryRandomAccessStream();
            using (var dw = new DataWriter(ras.GetOutputStreamAt(0)))
            {
                dw.WriteBytes(bytes);
                await dw.StoreAsync();
                dw.DetachStream();
            }
            ras.Seek(0);
            var dec = await BitmapDecoder.CreateAsync(ras);
            double w = dec.PixelWidth, h = dec.PixelHeight;
            const double maxSide = 2600;
            var transform = new BitmapTransform
            {
                ScaledWidth = (uint)Math.Max(1, w),
                ScaledHeight = (uint)Math.Max(1, h),
                InterpolationMode = BitmapInterpolationMode.Fant,
            };
            if (Math.Max(w, h) > maxSide)
            {
                double s = maxSide / Math.Max(w, h);
                transform.ScaledWidth = (uint)Math.Max(1, Math.Round(w * s));
                transform.ScaledHeight = (uint)Math.Max(1, Math.Round(h * s));
            }
            using var bmp = await dec.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
                ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
            var res = await engine.RecognizeAsync(bmp);
            return res?.Text ?? "";
        }
    }

    /// <summary>
    /// 高精度 OCR 接口：OpenAI 兼容 /chat/completions 视觉协议（Base URL + Key + 模型名，如 qwen-vl-ocr / PaddleOCR-VL）。
    /// 作为「OCR 识别」的高精度后端，与本地 Windows OCR 二选一（设置页切换）。
    /// </summary>
    public sealed class OcrApiEngine : IOcrEngine
    {
        public const string EngineId = "ocr-api";

        const string SystemPrompt =
            "你是一个高精度 OCR 引擎。只输出图片中能看到的全部文字，按原有阅读顺序分段；表格用 Markdown 表格；" +
            "看不清的字不要猜测，可省略。不要输出任何解释、前言或 Markdown 代码块围栏。";
        const string UserPrompt = "请识别这张图片里的全部文字。";

        readonly string _base, _key, _model;
        readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(180) };

        public OcrApiEngine(string baseUrl, string apiKey, string model)
        {
            _base = (baseUrl ?? "").Trim();
            _key = apiKey ?? "";
            _model = (model ?? "").Trim();
        }

        public string Id => EngineId;
        public string DisplayName => "OCR 高精度接口（OpenAI 兼容）";
        public string Category => OcrCategories.Ocr;
        public bool Supports(string ext) => KbExtractor.ImageExt.Contains(KbExtractor.NormalizeExt(ext));

        public async Task<OcrResult> RecognizeAsync(OcrRequest request, IProgress<ProgressInfo> progress, CancellationToken ct)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(_base) || string.IsNullOrWhiteSpace(_model))
                    return new OcrResult { Error = "OCR 接口配置不完整（请在「设置 → OCR 识别」填写 Base URL 与模型名）" };
                var bytes = await OcrImageBytes.LoadAsync(request, ct).ConfigureAwait(false);
                if (bytes == null || bytes.Length == 0) return new OcrResult { Error = "未提供图片" };
                bool fromData = request?.Data != null && request.Data.Length > 0;
                string mime = fromData && !string.IsNullOrEmpty(request.Mime)
                    ? request.Mime
                    : OcrImageBytes.MimeOf(KbExtractor.NormalizeExt(Path.GetExtension(request?.FilePath ?? "")));

                progress?.Report(new ProgressInfo { Fraction = 0.1, Stage = "提交 OCR 接口" });
                var b = _base.TrimEnd('/');
                var url = b.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase) ? b : b + "/chat/completions";
                var payload = new JsonObject
                {
                    ["model"] = _model,
                    ["temperature"] = 0,
                    ["stream"] = false,
                    ["messages"] = new JsonArray(
                        new JsonObject { ["role"] = "system", ["content"] = SystemPrompt },
                        new JsonObject
                        {
                            ["role"] = "user",
                            ["content"] = new JsonArray(
                                new JsonObject { ["type"] = "text", ["text"] = UserPrompt },
                                new JsonObject
                                {
                                    ["type"] = "image_url",
                                    ["image_url"] = new JsonObject { ["url"] = $"data:{mime};base64,{Convert.ToBase64String(bytes)}" },
                                }),
                        }),
                };
                using var req = new HttpRequestMessage(HttpMethod.Post, url);
                if (!string.IsNullOrEmpty(_key)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _key);
                req.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
                using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
                var txt = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    return new OcrResult { Error = $"OCR 接口返回 {(int)resp.StatusCode}：{Clip(txt)}" };
                string content = null;
                var node = JsonNode.Parse(txt)?.AsObject();
                var c = node?["choices"]?[0]?["message"]?["content"];
                if (c is JsonValue jv && jv.TryGetValue<string>(out var s)) content = s;
                else if (c is JsonArray arr)
                {
                    var sb = new StringBuilder();
                    foreach (var it in arr)
                        if (it is JsonObject o && o["text"] is JsonValue tv && tv.TryGetValue<string>(out var ts)) sb.Append(ts);
                    content = sb.ToString();
                }
                content = Clean(content);
                if (string.IsNullOrWhiteSpace(content))
                    return new OcrResult { Error = "OCR 接口没有返回文字：" + Clip(txt) };
                progress?.Report(new ProgressInfo { Fraction = 1, Stage = "完成" });
                return new OcrResult
                {
                    Blocks = new List<ContentBlock>
                    {
                        new ContentBlock { Text = content, Kind = "text", Locator = new SourceLocator { Page = request?.PageFrom ?? 1 } },
                    },
                };
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return new OcrResult { Error = ex.Message };
            }
        }

        static string Clean(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Trim();
            if (s.StartsWith("```"))
            {
                var nl = s.IndexOf('\n');
                if (nl > 0) s = s.Substring(nl + 1);
                if (s.EndsWith("```")) s = s.Substring(0, s.Length - 3);
            }
            return s.Trim();
        }

        static string Clip(string s) => s == null ? "" : (s.Length > 200 ? s.Substring(0, 200) : s);
    }
}
