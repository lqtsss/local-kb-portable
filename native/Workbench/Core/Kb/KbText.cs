using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using DocumentFormat.OpenXml.Wordprocessing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using VersOne.Epub;

namespace Workbench
{
    /// <summary>中文二元字组 + 英文单词的轻量分词（BM25 用）。</summary>
    public static class KbTokenizer
    {
        static readonly HashSet<string> StopBigrams = new(StringComparer.Ordinal)
        {
            "一个", "我们", "可以", "这个", "什么", "怎么", "如果", "因为", "所以", "但是", "不是", "没有",
            "就是", "还是", "以及", "或者", "关于", "对于", "由于", "通过", "进行", "使用", "需要", "可能",
            "应该", "已经", "自己", "他们", "你们", "这些", "那些", "时候", "现在", "今天", "昨天", "明天",
            "然后", "而且", "并且", "方面", "问题", "情况", "方法", "内容", "一下", "一些", "这里", "那里",
        };

        static readonly HashSet<char> StopChars = new("的了和是在有与及中为对就都而及之其或被把从到于以");

        public static bool IsCjk(char c) =>
            (c >= 0x4E00 && c <= 0x9FFF) || (c >= 0x3400 && c <= 0x4DBF) || (c >= 0xF900 && c <= 0xFAFF);

        public static List<string> Tokenize(string text)
        {
            var tokens = new List<string>();
            if (string.IsNullOrEmpty(text)) return tokens;

            var ascii = new StringBuilder();
            var cjk = new StringBuilder();

            void FlushAscii()
            {
                if (ascii.Length == 0) return;
                var w = ascii.ToString().ToLowerInvariant();
                ascii.Clear();
                if (w.Length >= 2 || (w.Length == 1 && char.IsDigit(w[0]))) tokens.Add(w);
            }

            void FlushCjk()
            {
                if (cjk.Length == 0) return;
                var s = cjk.ToString();
                cjk.Clear();
                int n = s.Length;
                if (n == 1)
                {
                    if (!StopChars.Contains(s[0])) tokens.Add(s);
                    return;
                }
                for (int i = 0; i + 1 < n; i++)
                {
                    var bg = s.Substring(i, 2);
                    if (!StopBigrams.Contains(bg)) tokens.Add(bg);
                }
            }

            foreach (char c in text)
            {
                if (IsCjk(c)) { FlushAscii(); cjk.Append(c); }
                else if (char.IsLetterOrDigit(c)) { FlushCjk(); ascii.Append(c); }
                else { FlushAscii(); FlushCjk(); }
            }
            FlushAscii();
            FlushCjk();
            return tokens;
        }
    }

    /// <summary>按段落 / 句子递归切块，带少量重叠。</summary>
    public static class KbChunker
    {
        static readonly Regex ParagraphSplit = new(@"\n\s*\n", RegexOptions.Compiled);

        public static List<string> Chunk(string text, int size = 512, int overlap = 50)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(text)) return result;
            size = Math.Max(120, size);
            overlap = Math.Max(0, Math.Min(overlap, size / 2));

            text = text.Replace("\r\n", "\n").Replace('\r', '\n');
            text = Regex.Replace(text, @"[ \t]+\n", "\n");
            text = Regex.Replace(text, @"\n{3,}", "\n\n");
            text = text.Trim();
            if (text.Length == 0) return result;

            var units = new List<string>();
            foreach (var para in ParagraphSplit.Split(text))
            {
                var p = para.Trim();
                if (p.Length == 0) continue;
                if (p.Length <= size)
                {
                    units.Add(p);
                    continue;
                }
                foreach (var sent in SplitSentences(p, size)) units.Add(sent);
            }

            var cur = new StringBuilder();
            string lastEmitted = null;

            void Emit()
            {
                var s = cur.ToString().Trim();
                cur.Clear();
                if (s.Length == 0) return;
                if (s == lastEmitted) return;
                result.Add(s);
                lastEmitted = s;
            }

            string Tail(string s)
            {
                if (overlap <= 0 || s.Length <= overlap) return "";
                var tail = s.Substring(s.Length - overlap);
                int cut = tail.LastIndexOfAny(new[] { '\n', '。', '！', '？', '；', '.', '!', '?', ';' });
                if (cut >= 0 && cut + 1 < tail.Length - 8) tail = tail.Substring(cut + 1);
                return tail.Trim();
            }

            foreach (var u in units)
            {
                if (cur.Length > 0 && cur.Length + 1 + u.Length > size)
                {
                    Emit();
                    var tail = lastEmitted != null ? Tail(lastEmitted) : "";
                    if (tail.Length > 0) cur.Append(tail);
                }
                if (cur.Length > 0) cur.Append('\n');
                cur.Append(u);
            }
            Emit();
            return result;
        }

        static IEnumerable<string> SplitSentences(string paragraph, int size)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < paragraph.Length; i++)
            {
                char c = paragraph[i];
                sb.Append(c);
                bool end = c == '。' || c == '！' || c == '？' || c == '!' || c == '?' || c == '；' || c == ';' || c == '\n';
                if ((end || sb.Length >= size) && sb.Length > 0)
                {
                    var s = sb.ToString().Trim();
                    sb.Clear();
                    if (s.Length == 0) continue;
                    if (s.Length <= size)
                    {
                        yield return s;
                    }
                    else
                    {
                        for (int k = 0; k < s.Length; k += size)
                            yield return s.Substring(k, Math.Min(size, s.Length - k));
                    }
                }
            }
            var rest = sb.ToString().Trim();
            if (rest.Length > 0)
            {
                if (rest.Length <= size) yield return rest;
                else for (int k = 0; k < rest.Length; k += size)
                    yield return rest.Substring(k, Math.Min(size, rest.Length - k));
            }
        }
    }

    /// <summary>PDF 类型检测结果：文本型 / 扫描型 / 混合型，及每页已抽取的文本（扫描页为空）。</summary>
    public sealed class PdfAnalysis
    {
        public int PageCount { get; set; }
        public List<string> PageTexts { get; set; } = new();
        /// <summary>需要 OCR 的页序号（0 起）。</summary>
        public List<int> ScannedPages { get; set; } = new();
        public int ScannedCount => ScannedPages.Count;
        public bool IsScanned => PageCount > 0 && ScannedPages.Count == PageCount;
        public bool IsMixed => ScannedPages.Count > 0 && ScannedPages.Count < PageCount;
        public bool IsText => ScannedPages.Count == 0;
        /// <summary>text | scanned | mixed</summary>
        public string Kind => IsText ? "text" : IsScanned ? "scanned" : "mixed";
        public string KindLabel => IsText ? "文本型" : IsScanned ? "扫描型" : "混合型";
    }

    /// <summary>多格式文本抽取：md/txt/html/csv/pdf/docx/xlsx/epub。</summary>
    public static class KbExtractor
    {
        public static readonly HashSet<string> SupportedExt = new(StringComparer.OrdinalIgnoreCase)
        {
            "md", "markdown", "txt", "rst", "adoc", "pdf", "epub", "docx", "xlsx", "csv", "json", "html", "htm", "log",
        };

        public static readonly HashSet<string> ImageExt = new(StringComparer.OrdinalIgnoreCase)
        {
            "png", "jpg", "jpeg", "webp", "bmp", "gif",
        };

        /// <summary>可交给 ASR 能力模块的音频 / 视频扩展名（导入时打开 ASR 开关且已注册对应能力才会处理）。</summary>
        public static readonly HashSet<string> AudioExt = new(StringComparer.OrdinalIgnoreCase)
        {
            "wav", "mp3", "m4a", "flac", "ogg", "opus", "aac", "wma", "amr",
            "mp4", "mkv", "mov", "webm", "avi",
        };

        static KbExtractor()
        {
            try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); } catch { }
        }

        public static string NormalizeExt(string ext) => (ext ?? "").Trim().TrimStart('.').ToLowerInvariant();

        public static string ExtractFile(string path)
        {
            var ext = NormalizeExt(Path.GetExtension(path));
            if (ext == "pdf")
            {
                using var doc = PdfDocument.Open(path);
                return ExtractPdf(doc);
            }
            return Extract(File.ReadAllBytes(path), ext);
        }

        public static string Extract(byte[] data, string ext)
        {
            ext = NormalizeExt(ext);
            if (data == null || data.Length == 0) return "";
            switch (ext)
            {
                case "md":
                case "markdown":
                case "txt":
                case "rst":
                case "adoc":
                case "csv":
                case "json":
                case "log":
                    return DecodeText(data);
                case "html":
                case "htm":
                    return StripHtml(DecodeText(data));
                case "pdf":
                    using (var ms = new MemoryStream(data, false))
                    using (var doc = PdfDocument.Open(ms))
                        return ExtractPdf(doc);
                case "docx":
                    return ExtractDocx(data);
                case "xlsx":
                    return ExtractXlsx(data);
                case "epub":
                    return ExtractEpub(data);
                default:
                    throw new NotSupportedException($"暂不支持 .{ext} 格式");
            }
        }

        static string ExtractPdf(PdfDocument doc)
        {
            var sb = new StringBuilder();
            foreach (var page in doc.GetPages())
            {
                try
                {
                    var t = ContentOrderTextExtractor.GetText(page);
                    if (!string.IsNullOrWhiteSpace(t))
                    {
                        sb.Append(t.Trim());
                        sb.Append("\n\n");
                    }
                }
                catch
                {
                    try
                    {
                        var t = page.Text;
                        if (!string.IsNullOrWhiteSpace(t)) sb.Append(t).Append("\n\n");
                    }
                    catch { }
                }
            }
            return sb.ToString();
        }

        /// <summary>逐页抽取文本并判断 PDF 类型：有效字符（非空白）不足 20 的页视为无文本层、需要 OCR。</summary>
        public static PdfAnalysis AnalyzePdf(byte[] data)
        {
            var res = new PdfAnalysis();
            using var ms = new MemoryStream(data, false);
            using var doc = PdfDocument.Open(ms);
            int idx = 0;
            foreach (var page in doc.GetPages())
            {
                string t = "";
                try { t = ContentOrderTextExtractor.GetText(page); }
                catch
                {
                    try { t = page.Text; } catch { }
                }
                t = (t ?? "").Trim();
                res.PageTexts.Add(t);
                res.PageCount++;
                int meaningful = 0;
                foreach (char c in t) if (!char.IsWhiteSpace(c)) meaningful++;
                if (meaningful < 20) res.ScannedPages.Add(idx);
                idx++;
            }
            return res;
        }

        /// <summary>
        /// 解析扫描页范围（1 起页码）。留空返回 null（全部）；支持 "1-3,5,8-" 与 "前3页"，全角标点自动兼容；
        /// 超出 PDF 总页数的页码忽略，一个都没命中时报错。
        /// </summary>
        public static HashSet<int> ParsePageRange(string spec, int pageCount)
        {
            var s = (spec ?? "").Trim();
            if (s.Length == 0) return null;
            foreach (var (from, to) in new[] { ('，', ','), ('、', ','), ('；', ','), (';', ','), ('～', '-'), ('~', '-'), ('—', '-'), ('–', '-'), ('－', '-') })
                s = s.Replace(from, to);
            if (s.StartsWith("前"))
            {
                var num = s.Substring(1).Trim().TrimEnd('页').Trim();
                if (int.TryParse(num, out int n) && n > 0)
                    return Enumerable.Range(1, Math.Min(n, pageCount)).ToHashSet();
                throw new ArgumentException($"页范围无法识别：「{spec}」，示例：1-3,7 或 前3页（留空=全部）");
            }
            var set = new HashSet<int>();
            foreach (var part in s.Split(new[] { ',', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int dash = part.IndexOf('-');
                if (dash < 0)
                {
                    if (!int.TryParse(part, out int p) || p <= 0)
                        throw new ArgumentException($"页范围无法识别：「{part}」，示例：1-3,7 或 前3页（留空=全部）");
                    if (p <= pageCount) set.Add(p);
                }
                else
                {
                    var a = part.Substring(0, dash).Trim();
                    var b = part.Substring(dash + 1).Trim();
                    int from = 1, to = pageCount;
                    if (a.Length > 0 && (!int.TryParse(a, out from) || from <= 0))
                        throw new ArgumentException($"页范围无法识别：「{part}」，示例：1-3,7 或 前3页（留空=全部）");
                    if (b.Length > 0 && (!int.TryParse(b, out to) || to <= 0))
                        throw new ArgumentException($"页范围无法识别：「{part}」，示例：1-3,7 或 前3页（留空=全部）");
                    if (from > to)
                        throw new ArgumentException($"页范围「{part}」的起始页大于结束页");
                    for (int p = from; p <= Math.Min(to, pageCount); p++) set.Add(p);
                }
            }
            if (set.Count == 0)
                throw new ArgumentException($"页范围「{spec}」没有落在 PDF 页数（共 {pageCount} 页）内");
            return set;
        }

        static string ExtractDocx(byte[] data)
        {
            using var ms = new MemoryStream(data, false);
            using var doc = WordprocessingDocument.Open(ms, false);
            var sb = new StringBuilder();
            var body = doc.MainDocumentPart?.Document?.Body;
            if (body != null)
            {
                foreach (var p in body.Descendants<Paragraph>())
                {
                    var t = p.InnerText;
                    if (!string.IsNullOrWhiteSpace(t)) sb.Append(t.Trim()).Append('\n');
                }
            }
            // 页眉页脚
            try
            {
                foreach (var hp in doc.MainDocumentPart.HeaderParts)
                    foreach (var p in hp.Header.Descendants<Paragraph>())
                        if (!string.IsNullOrWhiteSpace(p.InnerText)) sb.Append(p.InnerText.Trim()).Append('\n');
                foreach (var fp in doc.MainDocumentPart.FooterParts)
                    foreach (var p in fp.Footer.Descendants<Paragraph>())
                        if (!string.IsNullOrWhiteSpace(p.InnerText)) sb.Append(p.InnerText.Trim()).Append('\n');
            }
            catch { }
            return sb.ToString();
        }

        static string ExtractXlsx(byte[] data)
        {
            using var ms = new MemoryStream(data, false);
            using var doc = SpreadsheetDocument.Open(ms, false);
            var wbPart = doc.WorkbookPart;
            if (wbPart == null) return "";
            var sst = wbPart.SharedStringTablePart?.SharedStringTable;
            var sb = new StringBuilder();
            foreach (var wsPart in wbPart.WorksheetParts)
            {
                var ws = wsPart.Worksheet;
                if (ws == null) continue;
                foreach (var row in ws.Descendants<Row>())
                {
                    var cells = new List<string>();
                    foreach (var cell in row.Descendants<Cell>())
                    {
                        string val = cell.CellValue?.Text ?? "";
                        var dt = cell.DataType;
                        if (dt != null && dt.Value == CellValues.SharedString)
                        {
                            if (int.TryParse(val, out int idx) && sst != null && idx >= 0 && idx < sst.ChildElements.Count)
                                val = sst.ChildElements[idx].InnerText;
                        }
                        else if (cell.InlineString != null)
                        {
                            val = cell.InlineString.InnerText;
                        }
                        cells.Add((val ?? "").Trim());
                    }
                    var line = string.Join("\t", cells).Trim();
                    if (line.Length > 0) sb.Append(line).Append('\n');
                }
                sb.Append('\n');
            }
            return sb.ToString();
        }

        static string ExtractEpub(byte[] data)
        {
            using var ms = new MemoryStream(data, false);
            var book = EpubReader.ReadBook(ms);
            var sb = new StringBuilder();
            if (book?.ReadingOrder != null)
            {
                foreach (var item in book.ReadingOrder)
                {
                    try
                    {
                        var html = item.Content;
                        if (!string.IsNullOrWhiteSpace(html)) sb.Append(StripHtml(html)).Append("\n\n");
                    }
                    catch { }
                }
            }
            return sb.ToString();
        }

        static readonly Regex ScriptStyle = new(@"<(script|style)[^>]*>[\s\S]*?</\1>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex HeadTag = new(@"<head[^>]*>[\s\S]*?</head>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex BrTag = new(@"<br\s*/?>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex BlockEnd = new(@"</(p|div|li|h[1-6]|tr|section|article|blockquote|pre)>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex AnyTag = new(@"<[^>]+>", RegexOptions.Compiled);

        public static string StripHtml(string html)
        {
            if (string.IsNullOrEmpty(html)) return "";
            var s = ScriptStyle.Replace(html, " ");
            s = HeadTag.Replace(s, " ");
            s = BrTag.Replace(s, "\n");
            s = BlockEnd.Replace(s, "\n");
            s = AnyTag.Replace(s, " ");
            s = WebUtility.HtmlDecode(s);
            s = Regex.Replace(s, @"[ \t]+", " ");
            s = Regex.Replace(s, @"\n\s*\n+", "\n\n");
            return s.Trim();
        }

        public static string DecodeText(byte[] b)
        {
            if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF)
                return Encoding.UTF8.GetString(b, 3, b.Length - 3);
            if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE)
                return Encoding.Unicode.GetString(b, 2, b.Length - 2);
            if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF)
                return Encoding.BigEndianUnicode.GetString(b, 2, b.Length - 2);
            try
            {
                return new UTF8Encoding(false, true).GetString(b);
            }
            catch
            {
                try { return Encoding.GetEncoding("GB18030").GetString(b); }
                catch { return Encoding.UTF8.GetString(b); }
            }
        }
    }
}
