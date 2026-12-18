using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Workbench.Contracts;

namespace Workbench
{
    /// <summary>
    /// 直接用多模态问答模型当 OCR：把图片发给当前已配置的问答接口
    /// （OpenAI 兼容：content 数组里的 image_url data URI；Ollama：messages[].images base64），让模型只回文字。
    /// 它不是专用 OCR：截图 / 幻灯片 / 清晰印刷体 / 板书效果好；密集扫描件、复杂表格、手写要谨慎，
    /// 需要稳定结果时仍可安装专用 OCR 能力模块。只有问答模型已配置时 LocalKb 才把它注册进 CapabilityHub。
    /// </summary>
    public sealed class ChatVisionOcrEngine : IOcrEngine
    {
        public const string EngineId = "chat-vision";

        const string SystemPrompt =
            "你是一个 OCR 引擎。只输出图片中能看到的文字，按原有阅读顺序分段；表格用 Markdown 表格；" +
            "看不清的字不要猜测，可省略。不要输出任何解释、前言或 Markdown 代码块围栏。";

        const string UserPrompt = "请识别这张图片里的全部文字。";

        readonly Func<IChatProvider> _chat;

        public ChatVisionOcrEngine(Func<IChatProvider> chat)
        {
            _chat = chat;
        }

        public string Id => EngineId;
        public string DisplayName => "AI 图片识别（多模态问答模型）";
        public string Category => OcrCategories.AiVision;

        public bool Supports(string ext)
        {
            var e = (ext ?? "").Trim().TrimStart('.').ToLowerInvariant();
            return KbExtractor.ImageExt.Contains(e);
        }

        public async Task<OcrResult> RecognizeAsync(OcrRequest request, IProgress<ProgressInfo> progress, CancellationToken ct)
        {
            try
            {
                byte[] bytes;
                string mime;
                if (request != null && request.Data != null && request.Data.Length > 0)
                {
                    bytes = request.Data;
                    mime = string.IsNullOrEmpty(request.Mime) ? "image/png" : request.Mime;
                }
                else
                {
                    if (request == null || string.IsNullOrWhiteSpace(request.FilePath))
                        return new OcrResult { Error = "未提供图片路径" };
                    if (!File.Exists(request.FilePath))
                        return new OcrResult { Error = "图片不存在：" + request.FilePath };
                    var ext = KbExtractor.NormalizeExt(Path.GetExtension(request.FilePath));
                    bytes = await File.ReadAllBytesAsync(request.FilePath, ct).ConfigureAwait(false);
                    mime = MimeOf(ext);
                }
                var chat = _chat?.Invoke();
                if (chat == null || !chat.Ready || chat is NoneChatProvider)
                    return new OcrResult { Error = "未配置问答模型（请在「设置 → 模型」选择支持图片输入的多模态模型）" };

                progress?.Report(new ProgressInfo { Fraction = 0.1, Stage = "提交问答模型" });
                var text = await chat.ChatWithImagesAsync(SystemPrompt, UserPrompt,
                    new[] { new ChatImage { Data = bytes, Mime = mime } }, ct).ConfigureAwait(false);
                text = Clean(text);
                if (string.IsNullOrWhiteSpace(text))
                    return new OcrResult { Error = "问答模型没有返回文字（该模型可能不支持图片输入）" };
                progress?.Report(new ProgressInfo { Fraction = 1, Stage = "完成" });
                return new OcrResult
                {
                    Blocks = new List<ContentBlock>
                    {
                        new ContentBlock { Text = text, Kind = "text", Locator = new SourceLocator { Page = request.PageFrom ?? 1 } },
                    },
                };
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return new OcrResult { Error = ex.Message };
            }
        }

        static string MimeOf(string ext) => ext switch
        {
            "jpg" or "jpeg" => "image/jpeg",
            "webp" => "image/webp",
            "bmp" => "image/bmp",
            "gif" => "image/gif",
            _ => "image/png",
        };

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
    }
}
