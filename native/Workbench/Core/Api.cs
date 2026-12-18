using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Workbench.Contracts;

namespace Workbench
{
    public class ApiException : Exception
    {
        public ApiException(string message) : base(message) { }
    }

    // ── DTO（界面绑定用）────────────────────────────────────────────
    public class RuntimeDto
    {
        [JsonPropertyName("online")] public bool Online { get; set; }
        [JsonPropertyName("name")] public string Name { get; set; } = "ONNX Runtime";
        [JsonPropertyName("detail")] public string Detail { get; set; } = "";
        [JsonPropertyName("model")] public string Model { get; set; } = "";
        [JsonPropertyName("loaded")] public List<string> Loaded { get; set; } = new();
        [JsonPropertyName("want_model")] public string WantModel { get; set; } = "";
    }

    public class ProviderDto
    {
        [JsonPropertyName("label")] public string Label { get; set; } = "";
        [JsonPropertyName("kind")] public string Kind { get; set; } = "";
        [JsonPropertyName("base")] public string Base { get; set; } = "";
        [JsonPropertyName("model")] public string Model { get; set; } = "";
        [JsonPropertyName("ready")] public bool Ready { get; set; }
        [JsonPropertyName("in_use")] public bool InUse { get; set; }
        [JsonPropertyName("note")] public string Note { get; set; } = "";
        public string KindLabel => Kind == "embedding" ? "向量" : "生成";
        public string StateLabel => Ready ? (InUse ? "★ 在用" : "可用") : "不可用";
    }

    public class KbInfoDto
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("chunk_size")] public int ChunkSize { get; set; }
        [JsonPropertyName("chunk_overlap")] public int ChunkOverlap { get; set; }
        [JsonPropertyName("top_k_dense")] public int TopKDense { get; set; }
        [JsonPropertyName("top_k_sparse")] public int TopKSparse { get; set; }
        [JsonPropertyName("top_m_final")] public int TopMFinal { get; set; }
    }

    public class StatsDto
    {
        [JsonPropertyName("docs")] public int Docs { get; set; }
        [JsonPropertyName("chunks")] public int Chunks { get; set; }
    }

    public class StatusDto
    {
        [JsonPropertyName("runtime")] public RuntimeDto Runtime { get; set; } = new();
        [JsonPropertyName("providers")] public List<ProviderDto> Providers { get; set; } = new();
        [JsonPropertyName("stats")] public StatsDto Stats { get; set; } = new();
        [JsonPropertyName("kb")] public KbInfoDto Kb { get; set; } = new();
        [JsonPropertyName("data_dir")] public string DataDir { get; set; } = "";
        [JsonPropertyName("index_dir")] public string IndexDir { get; set; } = "";
        [JsonPropertyName("embed_dim")] public int EmbedDim { get; set; }
        [JsonPropertyName("index_matched")] public bool IndexMatched { get; set; }
        [JsonPropertyName("index_note")] public string IndexNote { get; set; } = "";
    }

    public class DocItemDto
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("type")] public string Type { get; set; } = "";
        [JsonPropertyName("size")] public string Size { get; set; } = "";
        [JsonPropertyName("chunks")] public int Chunks { get; set; }
        [JsonPropertyName("created")] public string Created { get; set; } = "";
        [JsonPropertyName("doc_id")] public string DocId { get; set; } = "";
        [JsonPropertyName("missing")] public bool Missing { get; set; }
        [JsonPropertyName("tags")] public List<string> Tags { get; set; } = new();
        [JsonPropertyName("image")] public string Image { get; set; }
        [JsonPropertyName("folder")] public string Folder { get; set; } = "";
        [JsonPropertyName("meta_only")] public bool MetaOnly { get; set; }

        [JsonIgnore] public string TagsText => Tags == null || Tags.Count == 0 ? "—" : string.Join("，", Tags);
        [JsonIgnore] public string StateText => Missing ? "源文件已删" : (MetaOnly ? "仅文件名/格式" : "已入库");
        [JsonIgnore] public string FolderText => string.IsNullOrEmpty(Folder) ? "—" : Folder;
    }

    public class DocsDto
    {
        [JsonPropertyName("items")] public List<DocItemDto> Items { get; set; } = new();
        [JsonPropertyName("pending")] public List<string> Pending { get; set; } = new();
        [JsonPropertyName("data_dir")] public string DataDir { get; set; } = "";
    }

    public class HitDto
    {
        [JsonPropertyName("doc")] public string Doc { get; set; } = "";
        [JsonPropertyName("chunk")] public int Chunk { get; set; }
        [JsonPropertyName("score")] public double Score { get; set; }
        [JsonPropertyName("content")] public string Content { get; set; } = "";
        [JsonPropertyName("folder")] public string Folder { get; set; } = "";
        [JsonPropertyName("image")] public string Image { get; set; }
    }

    public class SearchDto
    {
        [JsonPropertyName("hits")] public List<HitDto> Hits { get; set; } = new();
    }

    public class AskDto
    {
        [JsonPropertyName("answer")] public string Answer { get; set; } = "";
        [JsonPropertyName("hits")] public List<HitDto> Hits { get; set; } = new();
    }

    public class WatchEventDto
    {
        [JsonPropertyName("t")] public string T { get; set; } = "";
        [JsonPropertyName("kind")] public string Kind { get; set; } = "";
        [JsonPropertyName("text")] public string Text { get; set; } = "";
        public string Line => $"{T}  {Text}";
    }

    public class WatchDto
    {
        [JsonPropertyName("enabled")] public bool Enabled { get; set; }
        [JsonPropertyName("interval")] public int Interval { get; set; }
        [JsonPropertyName("last_scan")] public string LastScan { get; set; } = "";
        [JsonPropertyName("events")] public List<WatchEventDto> Events { get; set; } = new();
    }

    /// <summary>
    /// 界面层的数据入口：全部调用进程内 LocalKb（不再有 Python 后端、不再走 8899 端口）。
    /// 保留原来的方法签名，页面只需极少改动。
    /// </summary>
    public static class Api
    {
        static async Task EnsureAsync()
        {
            if (!await LocalKb.Instance.EnsureInitializedAsync().ConfigureAwait(false))
                throw new ApiException("知识库初始化失败：" + LocalKb.Instance.LastError);
        }

        public static Task<bool> InitAsync() => LocalKb.Instance.EnsureInitializedAsync();

        public static async Task<StatusDto> StatusAsync(CancellationToken ct = default)
        {
            await EnsureAsync().ConfigureAwait(false);
            return LocalKb.Instance.GetStatus();
        }

        public static async Task<DocsDto> DocsAsync(CancellationToken ct = default)
        {
            await EnsureAsync().ConfigureAwait(false);
            return LocalKb.Instance.GetDocs();
        }

        public static async Task<WatchDto> WatchAsync(CancellationToken ct = default)
        {
            await EnsureAsync().ConfigureAwait(false);
            return LocalKb.Instance.GetWatch();
        }

        public static async Task<List<(string Name, int Count)>> FoldersAsync(CancellationToken ct = default)
        {
            await EnsureAsync().ConfigureAwait(false);
            return ParsePairs(LocalKb.Instance.GetFolders(), "folders");
        }

        public static async Task<List<(string Name, int Count)>> TagsAsync(CancellationToken ct = default)
        {
            await EnsureAsync().ConfigureAwait(false);
            return ParsePairs(LocalKb.Instance.GetTags(), "tags");
        }

        static List<(string, int)> ParsePairs(JsonObject root, string key)
        {
            var res = new List<(string, int)>();
            try
            {
                if (root?[key] is JsonArray arr)
                    foreach (var it in arr)
                        if (it is JsonArray pair && pair.Count >= 2)
                            res.Add((pair[0]?.GetValue<string>() ?? "", pair[1]?.GetValue<int>() ?? 0));
            }
            catch { }
            return res;
        }

        public static async Task<SearchDto> SearchAsync(string q, int top, string folder, CancellationToken ct = default)
        {
            await EnsureAsync().ConfigureAwait(false);
            return await Task.Run(() => LocalKb.Instance.Search(q, top, folder), ct).ConfigureAwait(false);
        }

        public static async Task<AskDto> AskAsync(string q, int top, string folder, CancellationToken ct = default)
        {
            await EnsureAsync().ConfigureAwait(false);
            return await LocalKb.Instance.AskAsync(q, top, folder, ct).ConfigureAwait(false);
        }

        public static async Task<JsonObject> ScanAsync(CancellationToken ct = default)
        {
            await EnsureAsync().ConfigureAwait(false);
            return await LocalKb.Instance.ScanDataDirAsync(null, ct).ConfigureAwait(false);
        }

        /// <summary>导入开关：UseOcr（OCR 识别）/ UseAiVision（AI 图片识别）互斥；UseAsr 独立；ScanPages 为扫描页范围；其他格式默认只记文件名和格式。</summary>
        public static async Task<JsonObject> ImportAsync(List<string> paths, ImportOptions options = null, IProgress<string> progress = null, CancellationToken ct = default)
        {
            await EnsureAsync().ConfigureAwait(false);
            return await LocalKb.Instance.ImportPathsAsync(paths, options ?? new ImportOptions(), progress, ct).ConfigureAwait(false);
        }

        public static async Task<JsonObject> DeleteDocAsync(string docId, CancellationToken ct = default)
        {
            await EnsureAsync().ConfigureAwait(false);
            return await LocalKb.Instance.DeleteDocAsync(docId, ct).ConfigureAwait(false);
        }

        public static async Task<JsonObject> TagsUpdateAsync(List<string> docIds, List<string> tags, string op, CancellationToken ct = default)
        {
            await EnsureAsync().ConfigureAwait(false);
            return LocalKb.Instance.TagsUpdate(docIds, tags, op);
        }

        public static async Task<WatchDto> SetWatchAsync(bool enabled, CancellationToken ct = default)
        {
            await EnsureAsync().ConfigureAwait(false);
            return LocalKb.Instance.SetWatch(enabled);
        }

        public static async Task<JsonObject> UploadAsync(string filePath, ImportOptions options = null, IProgress<string> progress = null, CancellationToken ct = default)
        {
            await EnsureAsync().ConfigureAwait(false);
            return await LocalKb.Instance.UploadAsync(filePath, options ?? new ImportOptions(), progress, ct).ConfigureAwait(false);
        }

        /// <summary>导入时的能力开关状态：OCR 识别（本地/接口）、AI 图片识别（多模态问答模型）、ASR，以及显示用文案。</summary>
        public static (bool OcrReady, bool AiVisionReady, bool AsrReady, string OcrLabel, string AiLabel) CapabilityAvailability()
            => LocalKb.Instance.GetCapabilityState();

        public static string ImageUrl(string rel) => "";
    }
}
