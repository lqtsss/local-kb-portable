using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Workbench
{
    /// <summary>
    /// 文档的「入库参数指纹」：同名文件再次导入时判断识别参数或文件是否变化，
    /// 只有变化时才提示是否重新识别并替换旧文档（见 ImportOptions.ReplaceOnChange）。
    /// </summary>
    public sealed class ImportSig
    {
        public int V { get; set; } = 1;
        /// <summary>pdf | img | audio</summary>
        public string Kind { get; set; } = "";
        public long Size { get; set; }
        /// <summary>pdf: text | none | ocr | ai；img: ocr | ai；audio: asr</summary>
        public string Mode { get; set; } = "";
        /// <summary>识别引擎的稳定标识（本地 OCR / 高精度 OCR 接口模型 / 多模态问答模型 / ASR 模块），换后端或换模型会变。</summary>
        public string EngineKey { get; set; } = "";
        public string EngineLabel { get; set; } = "";
        /// <summary>已识别（或计划识别）的扫描页，从 1 起、升序。</summary>
        public List<int> Pages { get; set; } = new();
        /// <summary>人读描述。</summary>
        public string Label { get; set; } = "";

        static readonly JsonSerializerOptions JsonOpts = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        public string ToJson() => JsonSerializer.Serialize(this, JsonOpts);

        public static ImportSig TryParse(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try { return JsonSerializer.Deserialize<ImportSig>(json, JsonOpts); }
            catch { return null; }
        }

        /// <summary>[1,2,3,5] → "1-3、5"</summary>
        public static string Compress(IEnumerable<int> pages)
        {
            var ps = (pages ?? Enumerable.Empty<int>()).Where(x => x > 0).Distinct().OrderBy(x => x).ToList();
            if (ps.Count == 0) return "";
            var parts = new List<string>();
            int start = ps[0], prev = ps[0];
            for (int i = 1; i <= ps.Count; i++)
            {
                if (i < ps.Count && ps[i] == prev + 1) { prev = ps[i]; continue; }
                parts.Add(start == prev ? start.ToString() : (prev == start + 1 ? $"{start}、{prev}" : $"{start}-{prev}"));
                if (i < ps.Count) start = prev = ps[i];
            }
            return string.Join("、", parts);
        }

        public static string PageText(IEnumerable<int> pages)
        {
            var c = Compress(pages);
            return string.IsNullOrEmpty(c) ? "无" : "第" + c + "页";
        }

        static string Human(long n)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double v = Math.Max(0, n);
            int u = 0;
            while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
            return u == 0 ? $"{n} B" : $"{v:0.#} {units[u]}";
        }

        static List<int> Norm(List<int> pages) => (pages ?? new List<int>()).Where(x => x > 0).Distinct().OrderBy(v => v).ToList();

        static bool SamePages(List<int> a, List<int> b)
        {
            var x = Norm(a);
            var y = Norm(b);
            return x.Count == y.Count && x.SequenceEqual(y);
        }

        /// <summary>
        /// 比较旧文档的指纹与新一次导入的计划指纹，返回人读的变化项；空列表 = 参数相同，按原规则跳过即可。
        /// old 为 null 表示旧文档是升级前入库的、没有指纹记录。
        /// </summary>
        public static List<string> Diff(ImportSig old, ImportSig nw)
        {
            var changes = new List<string>();
            if (nw == null) return changes;
            if (old == null)
            {
                // 旧文档没有参数记录：只有这次要用识别能力（可能得到更完整的结果）时才值得提示替换
                if (nw.Mode == "ocr" || nw.Mode == "ai" || nw.Mode == "asr")
                    changes.Add($"旧文档没有入库参数记录，将按当前设置重新处理（{nw.Label}）");
                return changes;
            }
            if (old.Kind != nw.Kind)
            {
                changes.Add("文件类型变化，将按当前设置重新处理");
                return changes;
            }
            if (old.Size != nw.Size)
                changes.Add($"文件已变化（{Human(old.Size)} → {Human(nw.Size)}）");
            bool sameMode = old.Mode == nw.Mode && (old.EngineKey ?? "") == (nw.EngineKey ?? "");
            if (!sameMode)
            {
                changes.Add($"识别方式：{(string.IsNullOrEmpty(old.Label) ? old.Mode : old.Label)} → {(string.IsNullOrEmpty(nw.Label) ? nw.Mode : nw.Label)}");
            }
            else if (!SamePages(old.Pages, nw.Pages))
            {
                var op = Norm(old.Pages);
                var np = Norm(nw.Pages);
                var added = np.Except(op).ToList();
                var removed = op.Except(np).ToList();
                if (added.Count > 0 && removed.Count == 0)
                    changes.Add($"识别页范围扩大：{PageText(op)} → {PageText(np)}（新增{Compress(added)}页）");
                else
                    changes.Add($"识别页范围变化：{PageText(op)} → {PageText(np)}");
            }
            return changes;
        }
    }
}
