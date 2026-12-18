using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Workbench
{
    public interface IEmbeddingProvider : IDisposable
    {
        string Key { get; }
        string Label { get; }
        string BaseText { get; }
        string ModelName { get; }
        int Dim { get; }
        string LastError { get; }
        float[][] Embed(IReadOnlyList<string> texts, Action<int, int> progress = null);
        /// <summary>查询向量：默认与文档同样编码；带指令前缀的模型（Qwen3-Embedding 等）可覆写。</summary>
        float[][] EmbedQuery(string query) => Embed(new[] { query });
    }

    /// <summary>通用 ONNX 文本嵌入器（内置 BERT 类与 Qwen 类共用）。</summary>
    public interface IOnnxTextEmbedder : IDisposable
    {
        float[][] Embed(IReadOnlyList<string> texts, Action<int, int> progress = null);
    }

    /// <summary>内置 ONNX 文本嵌入：WordPiece 分词 + BERT 前向 + CLS/均值池化 + L2 归一化。</summary>
    public sealed class OnnxBertEmbedder : IOnnxTextEmbedder
    {
        readonly InferenceSession _session;
        readonly Dictionary<string, int> _vocab = new(StringComparer.Ordinal);
        readonly bool _hasTypeIds;
        readonly int _clsId, _sepId, _unkId;
        readonly string _pooling;
        public int Dim { get; }

        public OnnxBertEmbedder(byte[] modelBytes, string vocabText, int dim, string pooling)
        {
            var opts = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                IntraOpNumThreads = Math.Min(Math.Max(Environment.ProcessorCount, 1), 4),
                InterOpNumThreads = 1,
            };
            _session = modelBytes != null
                ? new InferenceSession(modelBytes, opts)
                : throw new ArgumentNullException(nameof(modelBytes));

            _pooling = string.IsNullOrWhiteSpace(pooling) ? "cls" : pooling.ToLowerInvariant();
            int idx = 0;
            foreach (var line in (vocabText ?? "").Split('\n'))
            {
                var tok = line.TrimEnd('\r');
                if (tok.Length == 0)
                {
                    // 词表里不会出现空行；若末尾空行忽略
                    continue;
                }
                _vocab[tok] = idx++;
            }
            _vocab.TryGetValue("[CLS]", out _clsId);
            _vocab.TryGetValue("[SEP]", out _sepId);
            _vocab.TryGetValue("[UNK]", out _unkId);

            var inputNames = new HashSet<string>(_session.InputMetadata.Keys, StringComparer.OrdinalIgnoreCase);
            _hasTypeIds = inputNames.Contains("token_type_ids");
            Dim = dim > 0 ? dim : 512;
        }

        public static OnnxBertEmbedder FromPath(string modelPath, string vocabPath, int dim, string pooling)
        {
            var opts = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                IntraOpNumThreads = Math.Min(Math.Max(Environment.ProcessorCount, 1), 4),
                InterOpNumThreads = 1,
            };
            return new OnnxBertEmbedder(File.ReadAllBytes(modelPath), File.ReadAllText(vocabPath, Encoding.UTF8), dim, pooling);
        }

        public static byte[] ReadEmbeddedBytes(string nameEndsWith)
        {
            var asm = Assembly.GetExecutingAssembly();
            var name = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith(nameEndsWith, StringComparison.OrdinalIgnoreCase));
            if (name == null) throw new FileNotFoundException("缺少内嵌资源：" + nameEndsWith);
            using var s = asm.GetManifestResourceStream(name);
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }

        public static string ReadEmbeddedText(string nameEndsWith)
        {
            var asm = Assembly.GetExecutingAssembly();
            var name = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith(nameEndsWith, StringComparison.OrdinalIgnoreCase));
            if (name == null) throw new FileNotFoundException("缺少内嵌资源：" + nameEndsWith);
            using var s = asm.GetManifestResourceStream(name);
            using var sr = new StreamReader(s, Encoding.UTF8);
            return sr.ReadToEnd();
        }

        List<string> BasicTokenize(string text)
        {
            var tokens = new List<string>();
            var sb = new StringBuilder();
            void Flush()
            {
                if (sb.Length == 0) return;
                tokens.Add(sb.ToString().ToLowerInvariant());
                sb.Clear();
            }
            foreach (char c in text ?? "")
            {
                if (KbTokenizer.IsCjk(c))
                {
                    Flush();
                    tokens.Add(c.ToString());
                }
                else if (char.IsWhiteSpace(c))
                {
                    Flush();
                }
                else if (char.IsControl(c) || CharUnicodeInfoIsFormat(c))
                {
                    continue;
                }
                else if (char.IsLetterOrDigit(c))
                {
                    sb.Append(c);
                }
                else
                {
                    Flush();
                    tokens.Add(c.ToString());
                }
            }
            Flush();
            return tokens;
        }

        static bool CharUnicodeInfoIsFormat(char c) => char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format;

        long[] Encode(string text, out int len)
        {
            var ids = new List<int>(64) { _clsId };
            const int maxTokens = 510;
            foreach (var tok in BasicTokenize(text))
            {
                if (ids.Count >= maxTokens) break;
                if (_vocab.TryGetValue(tok, out int id))
                {
                    if (ids.Count < maxTokens) ids.Add(id);
                    continue;
                }
                int start = 0;
                bool bad = false;
                var sub = new List<int>();
                while (start < tok.Length)
                {
                    int end = tok.Length;
                    int cur = -1;
                    while (end > start)
                    {
                        var piece = (start > 0 ? "##" : "") + tok.Substring(start, end - start);
                        if (_vocab.TryGetValue(piece, out int pid)) { cur = pid; break; }
                        end--;
                    }
                    if (cur < 0) { bad = true; break; }
                    sub.Add(cur);
                    start = end;
                }
                if (bad) continue; // 丢弃无法切分的符号，避免整句变 [UNK]
                foreach (var sid in sub)
                {
                    if (ids.Count >= maxTokens) break;
                    ids.Add(sid);
                }
            }
            ids.Add(_sepId);
            len = ids.Count;
            return ids.Select(i => (long)i).ToArray();
        }

        /// <summary>批量嵌入，返回 L2 归一化向量。</summary>
        public float[][] Embed(IReadOnlyList<string> texts, Action<int, int> progress = null)
        {
            var result = new float[texts.Count][];
            const int batchSize = 8;
            for (int b0 = 0; b0 < texts.Count; b0 += batchSize)
            {
                int n = Math.Min(batchSize, texts.Count - b0);
                var encoded = new long[n][];
                var lens = new int[n];
                int maxLen = 2;
                for (int i = 0; i < n; i++)
                {
                    encoded[i] = Encode(texts[b0 + i], out lens[i]);
                    if (lens[i] > maxLen) maxLen = lens[i];
                }

                var idData = new long[n * maxLen];
                var maskData = new long[n * maxLen];
                var typeData = _hasTypeIds ? new long[n * maxLen] : null;
                for (int i = 0; i < n; i++)
                {
                    var arr = encoded[i];
                    for (int j = 0; j < lens[i]; j++)
                    {
                        idData[i * maxLen + j] = arr[j];
                        maskData[i * maxLen + j] = 1;
                    }
                }

                var feeds = new List<NamedOnnxValue>
                {
                    NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(idData, new[] { n, maxLen })),
                    NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(maskData, new[] { n, maxLen })),
                };
                if (_hasTypeIds)
                    feeds.Add(NamedOnnxValue.CreateFromTensor("token_type_ids", new DenseTensor<long>(typeData, new[] { n, maxLen })));

                using var outputs = _session.Run(feeds);
                var outVal = outputs.First();
                var tensor = outVal.AsTensor<float>();
                var dims = tensor.Dimensions;
                int hidden = dims[dims.Length - 1];

                for (int i = 0; i < n; i++)
                {
                    var vec = new float[hidden];
                    if (dims.Length == 3)
                    {
                        int seq = dims[1];
                        if (_pooling == "mean")
                        {
                            int cnt = 0;
                            for (int j = 0; j < seq && j < lens[i]; j++)
                            {
                                for (int k = 0; k < hidden; k++) vec[k] += tensor[i, j, k];
                                cnt++;
                            }
                            if (cnt > 0) for (int k = 0; k < hidden; k++) vec[k] /= cnt;
                        }
                        else
                        {
                            for (int k = 0; k < hidden; k++) vec[k] = tensor[i, 0, k];
                        }
                    }
                    else if (dims.Length == 2)
                    {
                        for (int k = 0; k < hidden; k++) vec[k] = tensor[i, k];
                    }
                    Normalize(vec);
                    result[b0 + i] = vec;
                }
                progress?.Invoke(Math.Min(b0 + n, texts.Count), texts.Count);
            }
            return result;
        }

        static void Normalize(float[] v)
        {
            double s = 0;
            for (int i = 0; i < v.Length; i++) s += v[i] * (double)v[i];
            s = Math.Sqrt(s);
            if (s <= 1e-12) return;
            float inv = (float)(1.0 / s);
            for (int i = 0; i < v.Length; i++) v[i] *= inv;
        }

        public void Dispose()
        {
            try { _session?.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// Qwen3-Embedding 一类 decoder-only ONNX（如 onnx-community/Qwen3-Embedding-0.6B-ONNX）：
    /// ByteLevel BPE（tokenizer.json）+ position_ids + 空 KV 缓存 + last-token 池化 + L2 归一化。
    /// </summary>
    public sealed class QwenBpeEmbedder : IOnnxTextEmbedder
    {
        const string DefaultSplitRegex = @"(?i:'s|'t|'re|'ve|'m|'ll|'d)|[^\r\n\p{L}\p{N}]?\p{L}+|\p{N}| ?[^\s\p{L}\p{N}]+[\r\n]*|\s*[\r\n]+|\s+(?!\S)|\s+";

        readonly InferenceSession _session;
        readonly Dictionary<string, int> _vocab = new(StringComparer.Ordinal);
        readonly Dictionary<string, int> _ranks = new(StringComparer.Ordinal);
        readonly Regex _split;
        static readonly char[] ByteChars = BuildByteChars();
        readonly int _eosId = -1;
        readonly bool _appendEos;
        readonly int _maxTokens;
        readonly string _outputName;
        readonly bool _outFp16;

        public QwenBpeEmbedder(byte[] modelBytes, string tokenizerJson, int maxTokens = 1024)
            : this(modelBytes, null, tokenizerJson, maxTokens) { }

        /// <summary>按路径加载（支持外部权重文件 model.onnx_data）。</summary>
        public QwenBpeEmbedder(string modelPath, string tokenizerJson, int maxTokens = 1024)
            : this(null, modelPath ?? throw new ArgumentNullException(nameof(modelPath)), tokenizerJson, maxTokens) { }

        QwenBpeEmbedder(byte[] modelBytes, string modelPath, string tokenizerJson, int maxTokens)
        {
            if (modelBytes == null && modelPath == null) throw new ArgumentNullException(nameof(modelBytes));
            var root = JsonNode.Parse(tokenizerJson)?.AsObject() ?? throw new InvalidOperationException("tokenizer.json 解析失败");
            var model = root["model"]?.AsObject() ?? throw new InvalidOperationException("tokenizer.json 缺少 model");
            foreach (var kv in model["vocab"]?.AsObject() ?? new JsonObject())
            {
                try { _vocab[kv.Key] = kv.Value.GetValue<int>(); } catch { }
            }
            int r = 0;
            foreach (var m in model["merges"]?.AsArray() ?? new JsonArray())
            {
                string pair = null;
                if (m is JsonArray arr && arr.Count >= 2)
                    pair = (arr[0]?.GetValue<string>() ?? "") + "\u0001" + (arr[1]?.GetValue<string>() ?? "");
                else
                    pair = (m?.GetValue<string>() ?? "").Replace(' ', '\u0001');
                if (pair.Contains("\u0001") && !_ranks.ContainsKey(pair)) _ranks[pair] = r++;
            }
            foreach (var t in root["added_tokens"]?.AsArray() ?? new JsonArray())
            {
                var content = t?["content"]?.GetValue<string>();
                var id = t?["id"]?.GetValue<int>() ?? -1;
                if (content == "<|endoftext|>" && id >= 0) _eosId = id;
            }
            var regex = FindSplitRegex(root);
            _split = new Regex(string.IsNullOrEmpty(regex) ? DefaultSplitRegex : regex, RegexOptions.Compiled);
            _appendEos = _eosId >= 0 && (root["post_processor"]?.ToJsonString() ?? "").Contains("endoftext", StringComparison.Ordinal);
            _maxTokens = Math.Max(maxTokens, 16);

            int threads = Math.Min(Math.Max(Environment.ProcessorCount, 1), 4);
            if (int.TryParse(Environment.GetEnvironmentVariable("WB_ORT_THREADS"), out int envThreads) && envThreads > 0)
                threads = Math.Min(envThreads, Environment.ProcessorCount);
            var opts = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                IntraOpNumThreads = threads,
                InterOpNumThreads = 1,
            };
            _session = modelPath != null ? new InferenceSession(modelPath, opts) : new InferenceSession(modelBytes, opts);
            var outs = _session.OutputMetadata.Keys.ToList();
            _outputName = outs.FirstOrDefault(n => n.Equals("last_hidden_state", StringComparison.OrdinalIgnoreCase))
                          ?? outs.FirstOrDefault(n => n.Equals("sentence_embedding", StringComparison.OrdinalIgnoreCase))
                          ?? outs.FirstOrDefault();
            _outFp16 = _session.OutputMetadata.TryGetValue(_outputName, out var om) && om.ElementType == typeof(Float16);
        }

        public static QwenBpeEmbedder FromPath(string modelPath, string tokenizerPath, int maxTokens = 1024)
            => new QwenBpeEmbedder(modelPath, File.ReadAllText(tokenizerPath, Encoding.UTF8), maxTokens);

        /// <summary>调试：返回分词后的 (id, token) 列表（token 为 GPT-2 unicode 映射形式）。</summary>
        public List<(int id, string tok)> DebugTokenize(string text)
        {
            var map = new Dictionary<int, string>();
            foreach (var kv in _vocab) map[kv.Value] = kv.Key;
            var res = new List<(int, string)>();
            foreach (var id in EncodeIds(text))
                res.Add((id, map.TryGetValue(id, out var t) ? t : "●"));
            return res;
        }

        static string FindSplitRegex(JsonObject root)
        {
            try
            {
                var pre = root["pre_tokenizer"]?.AsObject();
                if (pre == null) return null;
                if ((pre["type"]?.GetValue<string>() ?? "") == "Split")
                    return pre["pattern"]?["Regex"]?.GetValue<string>();
                foreach (var p in pre["pretokenizers"]?.AsArray() ?? new JsonArray())
                {
                    var po = p?.AsObject();
                    if ((po?["type"]?.GetValue<string>() ?? "") == "Split")
                        return po["pattern"]?["Regex"]?.GetValue<string>();
                }
            }
            catch { }
            return null;
        }

        static char[] BuildByteChars()
        {
            static bool Visible(int b) => (b >= 33 && b <= 126) || (b >= 161 && b <= 172) || (b >= 174 && b <= 255);
            var map = new char[256];
            int n = 0;
            for (int b = 0; b < 256; b++) map[b] = Visible(b) ? (char)b : (char)(256 + n++);
            return map;
        }

        List<int> BpePiece(string piece)
        {
            var res = new List<int>();
            if (piece.Length == 0) return res;
            var syms = new List<string>(piece.Length);
            for (int i = 0; i < piece.Length; i++) syms.Add(piece.Substring(i, 1));
            while (syms.Count > 1)
            {
                int best = int.MaxValue, bi = -1;
                for (int i = 0; i + 1 < syms.Count; i++)
                {
                    if (_ranks.TryGetValue(syms[i] + "\u0001" + syms[i + 1], out int rk) && rk < best) { best = rk; bi = i; }
                }
                if (bi < 0) break;
                var a = syms[bi];
                var b = syms[bi + 1];
                var next = new List<string>(syms.Count);
                for (int i = 0; i < syms.Count;)
                {
                    if (i + 1 < syms.Count && syms[i] == a && syms[i + 1] == b) { next.Add(a + b); i += 2; }
                    else { next.Add(syms[i]); i++; }
                }
                syms = next;
            }
            foreach (var s in syms)
                if (_vocab.TryGetValue(s, out int id)) res.Add(id);
            return res;
        }

        List<int> EncodeIds(string text)
        {
            var ids = new List<int>();
            int limit = _maxTokens - (_appendEos ? 1 : 0);
            if (!string.IsNullOrEmpty(text))
            {
                try { text = text.Normalize(NormalizationForm.FormC); } catch { }
                foreach (Match m in _split.Matches(text))
                {
                    if (!m.Success || m.Length == 0) continue;
                    var bytes = Encoding.UTF8.GetBytes(m.Value);
                    var sb = new StringBuilder(bytes.Length);
                    foreach (var b in bytes) sb.Append(ByteChars[b]);
                    foreach (var id in BpePiece(sb.ToString()))
                    {
                        if (ids.Count >= limit) break;
                        ids.Add(id);
                    }
                    if (ids.Count >= limit) break;
                }
            }
            if (_appendEos) ids.Add(_eosId);
            return ids;
        }

        public float[][] Embed(IReadOnlyList<string> texts, Action<int, int> progress = null)
        {
            var result = new float[texts.Count][];
            int batchSize = 4;
            if (int.TryParse(Environment.GetEnvironmentVariable("WB_QWEN_BATCH"), out int envBatch) && envBatch > 0)
                batchSize = Math.Min(envBatch, 16);
            // 先全部分词，按 token 长度排序后分批，避免长短混批被 padding 拖慢
            var all = new List<int>[texts.Count];
            for (int i = 0; i < texts.Count; i++) all[i] = EncodeIds(texts[i]);
            var order = Enumerable.Range(0, texts.Count).OrderBy(i => all[i].Count).ToList();
            for (int b0 = 0; b0 < order.Count; b0 += batchSize)
            {
                int n = Math.Min(batchSize, order.Count - b0);
                var enc = new List<int>[n];
                int maxLen = 1;
                for (int i = 0; i < n; i++)
                {
                    enc[i] = all[order[b0 + i]];
                    if (enc[i].Count > maxLen) maxLen = enc[i].Count;
                }
                var idData = new long[n * maxLen];
                var maskData = new long[n * maxLen];
                var posData = new long[n * maxLen];
                for (int i = 0; i < n; i++)
                {
                    for (int j = 0; j < enc[i].Count; j++)
                    {
                        idData[i * maxLen + j] = enc[i][j];
                        maskData[i * maxLen + j] = 1;
                        posData[i * maxLen + j] = j;
                    }
                }

                var feeds = new List<NamedOnnxValue>();
                foreach (var kv in _session.InputMetadata)
                {
                    var name = kv.Key;
                    var low = name.ToLowerInvariant();
                    if (low == "input_ids")
                        feeds.Add(NamedOnnxValue.CreateFromTensor(name, new DenseTensor<long>(idData, new[] { n, maxLen })));
                    else if (low == "attention_mask")
                        feeds.Add(NamedOnnxValue.CreateFromTensor(name, new DenseTensor<long>(maskData, new[] { n, maxLen })));
                    else if (low == "position_ids")
                        feeds.Add(NamedOnnxValue.CreateFromTensor(name, new DenseTensor<long>(posData, new[] { n, maxLen })));
                    else
                    {
                        // 空 KV 缓存（past_key_values.N.key/value 等）：首维 batch=n，其余负维取 0 表示“无历史”
                        var src = kv.Value.Dimensions;
                        var dims = new int[src.Length];
                        for (int d = 0; d < src.Length; d++) dims[d] = src[d] > 0 ? src[d] : (d == 0 ? n : 0);
                        int count = 1;
                        foreach (var d in dims) count *= d;
                        if (kv.Value.ElementType == typeof(float))
                            feeds.Add(NamedOnnxValue.CreateFromTensor(name, new DenseTensor<float>(new float[count], dims)));
                        else if (kv.Value.ElementType == typeof(Float16))
                            feeds.Add(NamedOnnxValue.CreateFromTensor(name, new DenseTensor<Float16>(new Float16[count], dims)));
                        else
                            throw new NotSupportedException("不支持的模型输入类型：" + name + " / " + kv.Value.ElementType);
                    }
                }

                using var outputs = _session.Run(feeds, new[] { _outputName });
                var outVal = outputs.First();
                if (_outFp16)
                {
                    var t16 = outVal.AsTensor<Float16>();
                    var d16 = t16.Dimensions;
                    int h16 = d16[d16.Length - 1];
                    for (int i = 0; i < n; i++)
                    {
                        var vec = new float[h16];
                        if (d16.Length == 3)
                        {
                            int last = Math.Max(enc[i].Count - 1, 0);
                            for (int k = 0; k < h16; k++) vec[k] = t16[i, last, k].ToFloat();
                        }
                        else
                        {
                            for (int k = 0; k < h16 && k < t16.Length; k++) vec[k] = t16[i, k].ToFloat();
                        }
                        Normalize(vec);
                        result[order[b0 + i]] = vec;
                    }
                }
                else
                {
                    var tensor = outVal.AsTensor<float>();
                    var dims2 = tensor.Dimensions;
                    int hidden = dims2[dims2.Length - 1];
                    for (int i = 0; i < n; i++)
                    {
                        var vec = new float[hidden];
                        if (dims2.Length == 3)
                        {
                            int last = Math.Max(enc[i].Count - 1, 0);
                            for (int k = 0; k < hidden; k++) vec[k] = tensor[i, last, k];
                        }
                        else
                        {
                            for (int k = 0; k < hidden && k < tensor.Length; k++) vec[k] = tensor[i, k];
                        }
                        Normalize(vec);
                        result[order[b0 + i]] = vec;
                    }
                }
                progress?.Invoke(Math.Min(b0 + n, order.Count), order.Count);
            }
            return result;
        }

        static void Normalize(float[] vec)
        {
            double s = 0;
            for (int i = 0; i < vec.Length; i++) s += vec[i] * (double)vec[i];
            s = Math.Sqrt(s);
            if (s <= 1e-12) return;
            float inv = (float)(1.0 / s);
            for (int i = 0; i < vec.Length; i++) vec[i] *= inv;
        }

        public void Dispose()
        {
            try { _session?.Dispose(); } catch { }
        }
    }

    public sealed class OnnxEmbeddingProvider : IEmbeddingProvider
    {
        readonly IOnnxTextEmbedder _embedder;
        readonly string _key, _label, _base, _model, _queryPrefix;
        public int Dim { get; }
        public string LastError => "";
        public string Key => _key;
        public string Label => _label;
        public string BaseText => _base;
        public string ModelName => _model;

        OnnxEmbeddingProvider(IOnnxTextEmbedder embedder, string key, string label, string baseText, string model, int dim, string queryPrefix)
        {
            _embedder = embedder;
            _key = key;
            _label = label;
            _base = baseText;
            _model = model;
            _queryPrefix = queryPrefix ?? "";
            Dim = dim > 0 ? dim : 512;
        }

        /// <summary>内置 ONNX Runtime + 随程序内嵌的 bge-small-zh-v1.5（int8 量化）。</summary>
        public static OnnxEmbeddingProvider CreateBuiltin(ModelProfile p)
        {
            var bytes = OnnxBertEmbedder.ReadEmbeddedBytes("bge-small-zh-v1.5.onnx");
            var vocab = OnnxBertEmbedder.ReadEmbeddedText("bge-small-zh-v1.5.vocab.txt");
            var dim = p.Dim > 0 ? p.Dim : 512;
            var emb = new OnnxBertEmbedder(bytes, vocab, dim, p.Pooling);
            // 用一条测试文本确认真实输出维度
            var test = emb.Embed(new[] { "测试" });
            int realDim = test[0].Length;
            return new OnnxEmbeddingProvider(emb, $"builtin:{p.Model}:{realDim}", string.IsNullOrEmpty(p.Label) ? "内置 · bge-small-zh-v1.5" : p.Label,
                "ONNX Runtime（已内嵌）", p.Model, realDim, "");
        }

        /// <summary>机器上 models\&lt;名字&gt;\ 下自带 meta.json 的 ONNX 模型目录（BERT 类 vocab.txt，或 Qwen 类 tokenizer.json）。</summary>
        public static OnnxEmbeddingProvider CreateExternal(ModelProfile p, string dir, int dim, string pooling, string label)
        {
            var modelPath = Path.Combine(dir, "model.onnx");
            if (!File.Exists(modelPath))
            {
                var cand = Directory.GetFiles(dir, "*.onnx").OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase).FirstOrDefault();
                if (cand == null) throw new FileNotFoundException("模型目录里没有 .onnx 文件：" + dir);
                modelPath = cand;
            }
            var tokPath = Path.Combine(dir, "tokenizer.json");
            if (File.Exists(tokPath))
            {
                var qemb = QwenBpeEmbedder.FromPath(modelPath, tokPath);
                var qtest = qemb.Embed(new[] { "测试" });
                int qDim = qtest[0].Length;
                var qkey = $"onnx:{dir.ToLowerInvariant()}:{qDim}";
                return new OnnxEmbeddingProvider(qemb, qkey, label, "ONNX Runtime（本地文件 · Qwen BPE）", Path.GetFileName(dir), qDim, p.QueryPrefix);
            }
            var vocabPath = Path.Combine(dir, "vocab.txt");
            if (!File.Exists(vocabPath))
            {
                var anyVocab = Directory.GetFiles(dir, "*vocab*.txt").FirstOrDefault();
                if (anyVocab == null) throw new FileNotFoundException("模型目录里既没有 tokenizer.json 也没有 vocab.txt：" + dir);
                vocabPath = anyVocab;
            }
            var emb = OnnxBertEmbedder.FromPath(modelPath, vocabPath, dim > 0 ? dim : 512, pooling);
            var test = emb.Embed(new[] { "测试" });
            int realDim = test[0].Length;
            var key = $"onnx:{dir.ToLowerInvariant()}:{realDim}";
            return new OnnxEmbeddingProvider(emb, key, label, "ONNX Runtime（本地文件）", Path.GetFileName(dir), realDim, p.QueryPrefix);
        }

        public float[][] Embed(IReadOnlyList<string> texts, Action<int, int> progress = null) => _embedder.Embed(texts, progress);

        public float[][] EmbedQuery(string query)
        {
            var q = string.IsNullOrEmpty(_queryPrefix) ? query : _queryPrefix + query;
            return _embedder.Embed(new[] { q });
        }

        public void Dispose() => _embedder.Dispose();
    }

    /// <summary>本机 Ollama 嵌入（用户自己装了 Ollama 时的可选项，程序不会去启动/停止它）。</summary>
    public sealed class OllamaEmbeddingProvider : IEmbeddingProvider
    {
        readonly HttpClient _http;
        readonly string _base, _model, _label;
        public int Dim { get; private set; }
        public string LastError { get; private set; } = "";
        public string Key => $"ollama:{_base}:{_model}";
        public string Label => _label;
        public string BaseText => _base;
        public string ModelName => _model;

        public OllamaEmbeddingProvider(string baseUrl, string model, int dim, string label)
        {
            _base = string.IsNullOrWhiteSpace(baseUrl) ? "http://127.0.0.1:11434" : baseUrl.TrimEnd('/');
            _model = model ?? "";
            _label = string.IsNullOrWhiteSpace(label) ? $"本机 Ollama · {_model}" : label;
            Dim = dim;
            var handler = new HttpClientHandler { UseProxy = false };
            _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(180) };
        }

        public float[][] Embed(IReadOnlyList<string> texts, Action<int, int> progress = null)
        {
            var res = new float[texts.Count][];
            const int batch = 16;
            for (int b = 0; b < texts.Count; b += batch)
            {
                int n = Math.Min(batch, texts.Count - b);
                var arr = texts.Skip(b).Take(n).ToArray();
                var payload = new JsonObject { ["model"] = _model, ["input"] = new JsonArray(arr.Select(s => (JsonNode)JsonValue.Create(s)).ToArray()) };
                string body = payload.ToJsonString();
                using var content = new StringContent(body, Encoding.UTF8, "application/json");
                using var resp = _http.PostAsync(_base + "/api/embed", content).GetAwaiter().GetResult();
                string txt = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"Ollama 返回 {(int)resp.StatusCode}：{Trim(txt)}");
                var node = JsonNode.Parse(txt)?.AsObject();
                var embs = node?["embeddings"] as JsonArray;
                if (embs == null || embs.Count < n) throw new InvalidOperationException("Ollama 没有返回 embeddings：" + Trim(txt));
                for (int i = 0; i < n; i++)
                {
                    var vec = embs[i]?.AsArray().Select(x => x.GetValue<float>()).ToArray();
                    if (vec == null || vec.Length == 0) throw new InvalidOperationException("Ollama 返回了空向量");
                    res[b + i] = vec;
                }
                Dim = res[b].Length;
                progress?.Invoke(Math.Min(b + n, texts.Count), texts.Count);
            }
            return res;
        }

        static string Trim(string s) => s == null ? "" : (s.Length > 200 ? s.Substring(0, 200) : s);
        public void Dispose() => _http.Dispose();
    }

    /// <summary>OpenAI 兼容的 /embeddings 接口（阿里百炼、硅基流动、OpenAI 等）。</summary>
    public sealed class OpenAiEmbeddingProvider : IEmbeddingProvider
    {
        readonly HttpClient _http;
        readonly string _base, _key, _model, _label;
        public int Dim { get; private set; }
        public string LastError { get; private set; } = "";
        public string Key => $"openai:{_base}:{_model}";
        public string Label => _label;
        public string BaseText => _base;
        public string ModelName => _model;

        public OpenAiEmbeddingProvider(string baseUrl, string apiKey, string model, int dim, string label)
        {
            if (string.IsNullOrWhiteSpace(baseUrl)) throw new InvalidOperationException("请填写接口地址 Base URL");
            if (string.IsNullOrWhiteSpace(model)) throw new InvalidOperationException("请填写向量模型名");
            _base = baseUrl.TrimEnd('/');
            _key = apiKey ?? "";
            _model = model.Trim();
            _label = string.IsNullOrWhiteSpace(label) ? $"OpenAI 兼容 · {_model}" : label;
            Dim = dim;
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(180) };
        }

        public float[][] Embed(IReadOnlyList<string> texts, Action<int, int> progress = null)
        {
            var res = new float[texts.Count][];
            const int batch = 16;
            for (int b = 0; b < texts.Count; b += batch)
            {
                int n = Math.Min(batch, texts.Count - b);
                var arr = texts.Skip(b).Take(n).ToArray();
                var payload = new JsonObject { ["model"] = _model, ["input"] = new JsonArray(arr.Select(s => (JsonNode)JsonValue.Create(s)).ToArray()) };
                using var req = new HttpRequestMessage(HttpMethod.Post, _base + "/embeddings");
                if (!string.IsNullOrEmpty(_key)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _key);
                req.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
                using var resp = _http.SendAsync(req).GetAwaiter().GetResult();
                string txt = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"接口返回 {(int)resp.StatusCode}：{Trim(txt)}");
                var node = JsonNode.Parse(txt)?.AsObject();
                var data = node?["data"] as JsonArray;
                if (data == null || data.Count < n) throw new InvalidOperationException("接口没有返回 embeddings：" + Trim(txt));
                for (int i = 0; i < n; i++)
                {
                    var item = data.FirstOrDefault(x => x?["index"]?.GetValue<int>() == i) ?? data[i];
                    var vec = item?["embedding"]?.AsArray().Select(x => x.GetValue<float>()).ToArray();
                    if (vec == null || vec.Length == 0) throw new InvalidOperationException("接口返回了空向量");
                    res[b + i] = vec;
                }
                Dim = res[b].Length;
                progress?.Invoke(Math.Min(b + n, texts.Count), texts.Count);
            }
            return res;
        }

        static string Trim(string s) => s == null ? "" : (s.Length > 200 ? s.Substring(0, 200) : s);
        public void Dispose() => _http.Dispose();
    }

    public static class EmbeddingProviderFactory
    {
        public static IEmbeddingProvider Create(ModelProfile p, string root)
        {
            if (p == null) throw new InvalidOperationException("没有配置向量模型");
            switch (p.Kind)
            {
                case "builtin":
                    return OnnxEmbeddingProvider.CreateBuiltin(p);
                case "onnx":
                    {
                        var dir = string.IsNullOrWhiteSpace(p.Dir) ? Path.Combine(root, "models", p.Model) : p.Dir;
                        if (!Directory.Exists(dir)) throw new DirectoryNotFoundException("模型目录不存在：" + dir);
                        return OnnxEmbeddingProvider.CreateExternal(p, dir, p.Dim, p.Pooling, p.Label);
                    }
                case "ollama":
                    return new OllamaEmbeddingProvider(p.Base, p.Model, p.Dim, p.Label);
                case "openai":
                    return new OpenAiEmbeddingProvider(p.Base, p.Key, p.Model, p.Dim, p.Label);
                default:
                    throw new NotSupportedException("不支持的向量模型类型：" + p.Kind);
            }
        }

    }

    // ───────────────────────── 问答生成 ─────────────────────────
    public interface IChatProvider
    {
        string Label { get; }
        string BaseText { get; }
        string ModelName { get; }
        string Note { get; }
        bool Ready { get; }
        Task<string> ChatAsync(string system, string user, CancellationToken ct = default);

        /// <summary>多模态问答：附带图片。默认不支持；支持视觉的接口（OpenAI 兼容 / Ollama）会覆写。</summary>
        Task<string> ChatWithImagesAsync(string system, string user, IReadOnlyList<ChatImage> images, CancellationToken ct = default)
            => throw new NotSupportedException("当前问答模型不支持图片输入，请选用支持多模态（视觉）的模型");
    }

    /// <summary>发给多模态问答接口的图片（原始字节 + MIME 类型）。</summary>
    public sealed class ChatImage
    {
        public byte[] Data { get; set; }
        public string Mime { get; set; } = "image/png";
    }

    public sealed class NoneChatProvider : IChatProvider
    {
        public string Label => "不生成（仅检索片段）";
        public string BaseText => "—";
        public string ModelName => "—";
        public string Note => "默认 · 不需要任何接口";
        public bool Ready => true;
        public Task<string> ChatAsync(string system, string user, CancellationToken ct = default)
            => Task.FromResult("");
    }

    public sealed class OpenAiChatProvider : IChatProvider
    {
        readonly string _base, _key, _model;
        readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(300) };
        public string Label { get; }
        public string BaseText => _base;
        public string ModelName => _model;
        public string Note => (string.IsNullOrEmpty(_base) || string.IsNullOrEmpty(_model)) ? "配置不完整"
            : (string.IsNullOrEmpty(_key) ? "OpenAI 兼容接口（未填 Key，适合本机服务）" : "OpenAI 兼容接口");
        public bool Ready => !string.IsNullOrEmpty(_base) && !string.IsNullOrEmpty(_model);

        public OpenAiChatProvider(string baseUrl, string apiKey, string model, string label)
        {
            _base = (baseUrl ?? "").TrimEnd('/');
            _key = apiKey ?? "";
            _model = (model ?? "").Trim();
            Label = string.IsNullOrWhiteSpace(label) ? $"接口 · {_model}" : label;
        }

        public Task<string> ChatAsync(string system, string user, CancellationToken ct = default)
        {
            var payload = new JsonObject
            {
                ["model"] = _model,
                ["temperature"] = 0.2,
                ["stream"] = false,
                ["messages"] = new JsonArray(
                    new JsonObject { ["role"] = "system", ["content"] = system },
                    new JsonObject { ["role"] = "user", ["content"] = user }),
            };
            return SendAsync(payload, ct);
        }

        /// <summary>多模态：user 消息的 content 改为 [{type:"text"},{type:"image_url",image_url:{url:"data:...;base64,..."}}] 数组。</summary>
        public Task<string> ChatWithImagesAsync(string system, string user, IReadOnlyList<ChatImage> images, CancellationToken ct = default)
        {
            var parts = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = user } };
            if (images != null)
            {
                foreach (var img in images)
                {
                    if (img?.Data == null || img.Data.Length == 0) continue;
                    var mime = string.IsNullOrEmpty(img.Mime) ? "image/png" : img.Mime;
                    parts.Add(new JsonObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JsonObject { ["url"] = $"data:{mime};base64,{Convert.ToBase64String(img.Data)}" },
                    });
                }
            }
            var payload = new JsonObject
            {
                ["model"] = _model,
                ["temperature"] = 0.2,
                ["stream"] = false,
                ["messages"] = new JsonArray(
                    new JsonObject { ["role"] = "system", ["content"] = system },
                    new JsonObject { ["role"] = "user", ["content"] = parts }),
            };
            return SendAsync(payload, ct);
        }

        async Task<string> SendAsync(JsonObject payload, CancellationToken ct)
        {
            if (!Ready) throw new InvalidOperationException("问答模型配置不完整，请到「设置 → 模型」填写接口地址与模型名");
            using var req = new HttpRequestMessage(HttpMethod.Post, _base + "/chat/completions");
            if (!string.IsNullOrEmpty(_key)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _key);
            req.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            var txt = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"生成接口返回 {(int)resp.StatusCode}：{Clip(txt)}");
            var node = JsonNode.Parse(txt)?.AsObject();
            var content = node?["choices"]?[0]?["message"]?["content"]?.GetValue<string>();
            if (content == null) throw new InvalidOperationException("生成接口返回异常：" + Clip(txt));
            return content;
        }

        static string Clip(string s) => s == null ? "" : (s.Length > 200 ? s.Substring(0, 200) : s);
    }

    public sealed class OllamaChatProvider : IChatProvider
    {
        readonly string _base, _model;
        readonly HttpClient _http;
        public string Label { get; }
        public string BaseText => _base;
        public string ModelName => _model;
        public string Note => "本机 Ollama · 可离线使用";
        public bool Ready => !string.IsNullOrEmpty(_base) && !string.IsNullOrEmpty(_model);

        public OllamaChatProvider(string baseUrl, string model, string label)
        {
            _base = string.IsNullOrWhiteSpace(baseUrl) ? "http://127.0.0.1:11434" : baseUrl.TrimEnd('/');
            _model = (model ?? "").Trim();
            Label = string.IsNullOrWhiteSpace(label) ? $"本机 Ollama · {_model}" : label;
            _http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(600) };
        }

        public Task<string> ChatAsync(string system, string user, CancellationToken ct = default)
        {
            var payload = new JsonObject
            {
                ["model"] = _model,
                ["stream"] = false,
                ["messages"] = new JsonArray(
                    new JsonObject { ["role"] = "system", ["content"] = system },
                    new JsonObject { ["role"] = "user", ["content"] = user }),
            };
            return SendAsync(payload, ct);
        }

        /// <summary>多模态：Ollama 的图片放在 user 消息的 images 数组（base64 纯字符串，不带 data URI 前缀）。</summary>
        public Task<string> ChatWithImagesAsync(string system, string user, IReadOnlyList<ChatImage> images, CancellationToken ct = default)
        {
            var userMsg = new JsonObject { ["role"] = "user", ["content"] = user };
            var arr = new JsonArray();
            if (images != null)
            {
                foreach (var img in images)
                    if (img?.Data != null && img.Data.Length > 0) arr.Add(Convert.ToBase64String(img.Data));
            }
            if (arr.Count > 0) userMsg["images"] = arr;
            var payload = new JsonObject
            {
                ["model"] = _model,
                ["stream"] = false,
                ["messages"] = new JsonArray(
                    new JsonObject { ["role"] = "system", ["content"] = system },
                    userMsg),
            };
            return SendAsync(payload, ct);
        }

        async Task<string> SendAsync(JsonObject payload, CancellationToken ct)
        {
            if (!Ready) throw new InvalidOperationException("Ollama 模型名不能为空");
            using var content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync(_base + "/api/chat", content, ct).ConfigureAwait(false);
            var txt = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"Ollama 返回 {(int)resp.StatusCode}：{Clip(txt)}");
            var node = JsonNode.Parse(txt)?.AsObject();
            var content2 = node?["message"]?["content"]?.GetValue<string>();
            if (content2 == null) throw new InvalidOperationException("Ollama 返回异常：" + Clip(txt));
            return content2;
        }

        static string Clip(string s) => s == null ? "" : (s.Length > 200 ? s.Substring(0, 200) : s);
    }

    public static class ChatProviderFactory
    {
        public static IChatProvider Create(ModelProfile p)
        {
            if (p == null || p.Kind == "none") return new NoneChatProvider();
            return p.Kind switch
            {
                "ollama" => new OllamaChatProvider(p.Base, p.Model, p.Label),
                "openai" => new OpenAiChatProvider(p.Base, p.Key, p.Model, p.Label),
                _ => new NoneChatProvider(),
            };
        }
    }
}
