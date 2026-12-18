using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Workbench.Contracts;

namespace Workbench
{
    internal sealed class KbDoc
    {
        public string DocId { get; set; } = "";
        public string Name { get; set; } = "";
        public string FileType { get; set; } = "";
        public long FileSize { get; set; }
        public int ChunkCount { get; set; }
        public string CreatedAt { get; set; } = "";
        public string UpdatedAt { get; set; } = "";
        public string Folder { get; set; } = "";
        public string Root { get; set; } = "";
        public string Image { get; set; } = "";
        public string Origin { get; set; } = "";
        /// <summary>其他不支持的格式：只记录文件名、格式与大小，不解析内容。</summary>
        public bool MetaOnly { get; set; }
        /// <summary>入库参数指纹（ImportSig JSON）：同名重新导入时判断识别方式 / 页范围 / 文件是否变化。</summary>
        public string Sig { get; set; } = "";
        public List<string> Tags { get; set; } = new();
    }

    /// <summary>PDF 导入明细：类型（text/scanned/mixed）、总页数、已识别 / 未识别 / 失败的页码（从 1 起）。</summary>
    public sealed class PdfImportReport
    {
        public string Kind { get; set; } = "";
        public int Pages { get; set; }
        public bool MetaFallback { get; set; }
        public List<int> Recognized { get; } = new();
        public List<int> Skipped { get; } = new();
        public List<int> Failed { get; } = new();
        public string LastError { get; set; } = "";

        /// <summary>给导入结果与界面提示用的一句话说明；文本型或无需说明时返回空串。</summary>
        public string Note()
        {
            if (string.IsNullOrEmpty(Kind) || Kind == "text") return "";
            if (MetaFallback)
                return $"扫描型 {Pages} 页未识别，已按仅文件名/格式入库（勾选识别后同名重新导入会自动替换）";
            var parts = new List<string>();
            if (Recognized.Count > 0) parts.Add($"已识别 {Recognized.Count} 页");
            if (Skipped.Count > 0) parts.Add($"未识别 {Skipped.Count} 页");
            if (Failed.Count > 0) parts.Add($"失败 {Failed.Count} 页" + (string.IsNullOrWhiteSpace(LastError) ? "" : $"（{LastError}）"));
            return parts.Count == 0 ? "" : $"{Kind switch { "scanned" => "扫描型", "mixed" => "混合型", _ => "PDF" }}共 {Pages} 页：" + string.Join("，", parts);
        }
    }

    public sealed class DiscoveredModels
    {
        public bool OllamaOnline { get; set; }
        public string OllamaBase { get; set; } = "http://127.0.0.1:11434";
        public List<string> OllamaModels { get; set; } = new();
        public List<ExternalModelInfo> External { get; set; } = new();
    }

    public sealed class ExternalModelInfo
    {
        public string Name { get; set; } = "";
        public string Dir { get; set; } = "";
        public string Label { get; set; } = "";
        public int Dim { get; set; }
        public string Pooling { get; set; } = "cls";
        /// <summary>qwen（tokenizer.json，last 池化）或 bert（vocab.txt）</summary>
        public string Tokenizer { get; set; } = "bert";
        public string QueryPrefix { get; set; } = "";
    }

    /// <summary>
    /// 进程内知识库：SQLite 存储 + 自写切块/BM25 + 内嵌 ONNX 向量模型 + 内存向量检索。
    /// 不再依赖 Python、Ollama（Ollama/API 仅作为用户可选的模型来源）。
    /// </summary>
    public sealed class LocalKb : IDisposable
    {
        public static LocalKb Instance { get; } = new();

        public const string KbName = "主库";
        public const int ChunkSize = 512;
        public const int ChunkOverlap = 50;
        public const int TopKDense = 50;
        public const int TopKSparse = 50;
        public const int TopMFinal = 5;

        static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
        {
            "node_modules", ".git", "__pycache__", ".venv", "venv", "index", "lib", "logs", "models",
        };

        const string SystemPrompt =
            "你是一个知识库问答助手。只能依据下面提供的【资料片段】回答。" +
            "回答时用 [1][2] 标注引用的片段序号；资料里没有的内容，直接说「资料里没有提到」。" +
            "不要编造。";

        public string LastError { get; private set; } = "";
        public string EmbedError { get; private set; } = "";
        public string DbPath => Path.Combine(Paths.DataDir, "kb.sqlite");
        public string ModelsDir => Path.Combine(Paths.Root, "models");
        public string UploadsDir => Path.Combine(Paths.DataDir, "uploads");

        readonly object _gate = new();
        readonly SemaphoreSlim _initLock = new(1, 1);
        readonly SemaphoreSlim _writeGate = new(1, 1);
        bool _initialized;
        SqliteConnection _db;

        KbModelConfig _config = new();
        IEmbeddingProvider _embedder;
        IChatProvider _chat = new NoneChatProvider();
        ChatVisionOcrEngine _chatVision;

        // 数据库里已建好的索引信息
        string _indexKey = "";
        int _indexDim;
        string _indexLabel = "";
        string _indexModel = "";

        // 内存态
        List<KbDoc> _docOrder = new();
        Dictionary<string, KbDoc> _docs = new(StringComparer.Ordinal);
        List<KbChunk> _chunks = new();
        Dictionary<long, int> _chunkPos = new();
        List<float[]> _vectors; // 与 _chunks 对齐；仅 _denseReady 时有效
        bool _denseReady;
        KbBm25 _bm25 = KbBm25.Build(new List<KbChunk>());

        // 自动监控
        bool _watchEnabled;
        Task _watchTask;
        readonly int _watchInterval = 8;
        string _watchLastScan = "";
        readonly List<WatchEventDto> _watchEvents = new();

        LocalKb() { }

        // ───────────────────────── 初始化 ─────────────────────────
        public async Task<bool> EnsureInitializedAsync()
        {
            if (_initialized) return true;
            await _initLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_initialized) return true;
                await Task.Run(Initialize).ConfigureAwait(false);
                _initialized = true;
                LastError = "";
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                return false;
            }
            finally
            {
                _initLock.Release();
            }
        }

        void Initialize()
        {
            Directory.CreateDirectory(Paths.DataDir);
            Directory.CreateDirectory(UploadsDir);
            Directory.CreateDirectory(Paths.IndexDir);

            _config = ModelConfigStore.Load();

            var cs = new SqliteConnectionStringBuilder
            {
                DataSource = DbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Private,
            }.ToString();
            _db = new SqliteConnection(cs);
            _db.Open();
            Exec("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;");
            CreateSchema();
            MigrateLegacyIfNeeded();
            LoadMemoryLocked();
            InitProvidersLocked();
        }

        void CreateSchema()
        {
            Exec(@"
CREATE TABLE IF NOT EXISTS meta (k TEXT PRIMARY KEY, v TEXT);
CREATE TABLE IF NOT EXISTS docs (
  doc_id TEXT PRIMARY KEY,
  name TEXT NOT NULL,
  file_type TEXT NOT NULL DEFAULT '',
  file_size INTEGER NOT NULL DEFAULT 0,
  chunk_count INTEGER NOT NULL DEFAULT 0,
  created_at TEXT NOT NULL DEFAULT '',
  updated_at TEXT NOT NULL DEFAULT '',
  folder TEXT NOT NULL DEFAULT '',
  root TEXT NOT NULL DEFAULT '',
  tags TEXT NOT NULL DEFAULT '[]',
  image TEXT NOT NULL DEFAULT '',
  origin TEXT NOT NULL DEFAULT ''
);
CREATE INDEX IF NOT EXISTS idx_docs_name ON docs(name);
CREATE TABLE IF NOT EXISTS chunks (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  doc_id TEXT NOT NULL,
  chunk_index INTEGER NOT NULL,
  text TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_chunks_doc ON chunks(doc_id);
CREATE TABLE IF NOT EXISTS embeddings (
  chunk_id INTEGER PRIMARY KEY,
  dim INTEGER NOT NULL,
  vec BLOB NOT NULL
);");
            EnsureColumn("docs", "meta_only", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumn("docs", "sig", "TEXT NOT NULL DEFAULT ''");
        }

        /// <summary>旧库平滑升级：缺列时 ALTER TABLE 补上，不动已有数据。</summary>
        void EnsureColumn(string table, string column, string decl)
        {
            bool has = false;
            using (var cmd = _db.CreateCommand())
            {
                cmd.CommandText = "PRAGMA table_info(" + table + ")";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (string.Equals(r.GetString(1), column, StringComparison.OrdinalIgnoreCase)) { has = true; break; }
                }
            }
            if (!has) Exec($"ALTER TABLE {table} ADD COLUMN {column} {decl};");
        }

        // ───────────────────────── SQL 小工具 ─────────────────────────
        void Exec(string sql, SqliteTransaction tx = null)
        {
            using var cmd = _db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        string GetMeta(string key)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT v FROM meta WHERE k=$k";
            cmd.Parameters.AddWithValue("$k", key);
            var v = cmd.ExecuteScalar();
            return v == null || v == DBNull.Value ? null : Convert.ToString(v);
        }

        void SetMeta(string key, string val, SqliteTransaction tx = null)
        {
            using var cmd = _db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO meta(k,v) VALUES($k,$v) ON CONFLICT(k) DO UPDATE SET v=excluded.v";
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$v", val ?? "");
            cmd.ExecuteNonQuery();
        }

        // ───────────────────────── 旧索引迁移 ─────────────────────────
        void MigrateLegacyIfNeeded()
        {
            using (var c = _db.CreateCommand())
            {
                c.CommandText = "SELECT COUNT(*) FROM docs";
                if (Convert.ToInt64(c.ExecuteScalar()) > 0) return;
            }
            var oldDir = Path.Combine(Paths.Root, "index");
            var kbDbPath = Path.Combine(oldDir, "kb.db");
            if (!File.Exists(kbDbPath)) return;
            var docDbPath = Directory.Exists(oldDir)
                ? Directory.GetFiles(oldDir, "doc.db", SearchOption.AllDirectories).FirstOrDefault()
                : null;
            if (docDbPath == null) return;

            try
            {
                var tagsMap = ReadJsonObject(Path.Combine(oldDir, "tags.json"));
                var srcMap = ReadJsonObject(Path.Combine(oldDir, "sources.json"));
                var mediaMap = ReadJsonObject(Path.Combine(oldDir, "media.json"));

                var docs = new List<KbDoc>();
                using (var oldKb = OpenReadOnly(kbDbPath))
                using (var cmd = oldKb.CreateCommand())
                {
                    cmd.CommandText = "SELECT doc_id, doc_name, file_type, file_size, chunk_count, created_at FROM kb_documents ORDER BY id";
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        var id = r.IsDBNull(0) ? "" : r.GetString(0);
                        var doc = new KbDoc
                        {
                            DocId = id,
                            Name = r.IsDBNull(1) ? "" : r.GetString(1),
                            FileType = r.IsDBNull(2) ? "" : r.GetString(2),
                            FileSize = r.IsDBNull(3) ? 0 : Convert.ToInt64(r.GetValue(3)),
                            ChunkCount = r.IsDBNull(4) ? 0 : Convert.ToInt32(r.GetValue(4)),
                            CreatedAt = ShortTime(r.IsDBNull(5) ? "" : Convert.ToString(r.GetValue(5))),
                        };
                        doc.UpdatedAt = doc.CreatedAt;
                        if (srcMap.TryGetValue(id, out var sv) && sv is JsonObject so)
                        {
                            doc.Folder = so["folder"]?.GetValue<string>() ?? "";
                            doc.Root = so["root"]?.GetValue<string>() ?? "";
                        }
                        if (tagsMap.TryGetValue(id, out var tv) && tv is JsonObject to && to["tags"] is JsonArray ta)
                            doc.Tags = ta.Select(x => x?.GetValue<string>() ?? "").Where(x => x.Length > 0).ToList();
                        if (mediaMap.TryGetValue(id, out var mv))
                            doc.Image = mv?.GetValue<string>() ?? "";
                        docs.Add(doc);
                    }
                }
                if (docs.Count == 0) return;
                var byId = docs.ToDictionary(d => d.DocId, d => d, StringComparer.Ordinal);

                using var tx = _db.BeginTransaction();
                var insDoc = _db.CreateCommand();
                insDoc.Transaction = tx;
                insDoc.CommandText = @"INSERT OR REPLACE INTO docs(doc_id,name,file_type,file_size,chunk_count,created_at,updated_at,folder,root,tags,image,origin)
VALUES($id,$name,$type,$size,$chunks,$created,$updated,$folder,$root,$tags,$image,'')";
                var pId = insDoc.Parameters.Add("$id", SqliteType.Text);
                var pName = insDoc.Parameters.Add("$name", SqliteType.Text);
                var pType = insDoc.Parameters.Add("$type", SqliteType.Text);
                var pSize = insDoc.Parameters.Add("$size", SqliteType.Integer);
                var pChunks = insDoc.Parameters.Add("$chunks", SqliteType.Integer);
                var pCreated = insDoc.Parameters.Add("$created", SqliteType.Text);
                var pUpdated = insDoc.Parameters.Add("$updated", SqliteType.Text);
                var pFolder = insDoc.Parameters.Add("$folder", SqliteType.Text);
                var pRoot = insDoc.Parameters.Add("$root", SqliteType.Text);
                var pTags = insDoc.Parameters.Add("$tags", SqliteType.Text);
                var pImage = insDoc.Parameters.Add("$image", SqliteType.Text);
                foreach (var d in docs)
                {
                    pId.Value = d.DocId; pName.Value = d.Name; pType.Value = d.FileType; pSize.Value = d.FileSize;
                    pChunks.Value = d.ChunkCount; pCreated.Value = d.CreatedAt; pUpdated.Value = d.UpdatedAt;
                    pFolder.Value = d.Folder; pRoot.Value = d.Root; pTags.Value = JsonSerializer.Serialize(d.Tags); pImage.Value = d.Image;
                    insDoc.ExecuteNonQuery();
                }

                var insChunk = _db.CreateCommand();
                insChunk.Transaction = tx;
                insChunk.CommandText = "INSERT INTO chunks(doc_id,chunk_index,text) VALUES($d,$i,$t)";
                var cD = insChunk.Parameters.Add("$d", SqliteType.Text);
                var cI = insChunk.Parameters.Add("$i", SqliteType.Integer);
                var cT = insChunk.Parameters.Add("$t", SqliteType.Text);

                var counts = new Dictionary<string, int>(StringComparer.Ordinal);
                int totalChunks = 0;
                using (var oldDoc = OpenReadOnly(docDbPath))
                using (var cmd = oldDoc.CreateCommand())
                {
                    cmd.CommandText = "SELECT doc_id, text, metadata FROM documents ORDER BY id";
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        var text = r.IsDBNull(1) ? "" : r.GetString(1);
                        var metaStr = r.IsDBNull(2) ? "" : r.GetString(2);
                        string kbDocId = null; int chunkIndex = -1;
                        try
                        {
                            var m = JsonNode.Parse(metaStr)?.AsObject();
                            kbDocId = m?["kb_doc_id"]?.GetValue<string>();
                            chunkIndex = m?["chunk_index"]?.GetValue<int>() ?? -1;
                        }
                        catch { }
                        if (kbDocId == null || !byId.ContainsKey(kbDocId)) continue;
                        if (chunkIndex < 0) chunkIndex = counts.TryGetValue(kbDocId, out int old) ? old : 0;
                        cD.Value = kbDocId; cI.Value = chunkIndex; cT.Value = text ?? "";
                        insChunk.ExecuteNonQuery();
                        counts[kbDocId] = chunkIndex + 1;
                        totalChunks++;
                    }
                }
                // 校准每篇文档的分块数
                foreach (var kv in counts)
                {
                    using var up = _db.CreateCommand();
                    up.Transaction = tx;
                    up.CommandText = "UPDATE docs SET chunk_count=$c WHERE doc_id=$d";
                    up.Parameters.AddWithValue("$c", kv.Value);
                    up.Parameters.AddWithValue("$d", kv.Key);
                    up.ExecuteNonQuery();
                }
                SetMeta("embed_key", "", tx);
                SetMeta("embed_dim", "0", tx);
                SetMeta("migrated_from", "legacy-index", tx);
                tx.Commit();
                try { File.AppendAllText(Path.Combine(Paths.DataDir, "app.log"), $"{DateTime.Now:MM-dd HH:mm:ss}  已从旧索引迁移 {docs.Count} 篇文档 / {totalChunks} 个分块{Environment.NewLine}", Encoding.UTF8); } catch { }
            }
            catch
            {
                // 迁移失败时保持空库可正常使用，不阻塞启动
                try { Exec("DELETE FROM chunks; DELETE FROM docs; DELETE FROM meta WHERE k IN ('embed_key','embed_dim','migrated_from');"); } catch { }
            }
        }

        static SqliteConnection OpenReadOnly(string path)
        {
            var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Cache = SqliteCacheMode.Private }.ToString());
            c.Open();
            return c;
        }

        static Dictionary<string, JsonNode> ReadJsonObject(string path)
        {
            var res = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
            try
            {
                if (!File.Exists(path)) return res;
                var o = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8))?.AsObject();
                if (o != null) foreach (var kv in o) res[kv.Key] = kv.Value;
            }
            catch { }
            return res;
        }

        static string ShortTime(string s) => string.IsNullOrEmpty(s) ? "" : (s.Length > 19 ? s.Substring(0, 19) : s);

        // ───────────────────────── 内存加载 ─────────────────────────
        void LoadMemoryLocked()
        {
            _docs.Clear();
            _docOrder.Clear();
            _chunks.Clear();
            _chunkPos.Clear();
            _vectors = null;
            _denseReady = false;

            using (var cmd = _db.CreateCommand())
            {
                cmd.CommandText = "SELECT doc_id,name,file_type,file_size,chunk_count,created_at,updated_at,folder,root,tags,image,origin,meta_only,sig FROM docs ORDER BY created_at ASC, doc_id ASC";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var d = new KbDoc
                    {
                        DocId = r.GetString(0),
                        Name = r.GetString(1),
                        FileType = r.GetString(2),
                        FileSize = r.GetInt64(3),
                        ChunkCount = r.GetInt32(4),
                        CreatedAt = r.GetString(5),
                        UpdatedAt = r.GetString(6),
                        Folder = r.GetString(7),
                        Root = r.GetString(8),
                        Image = r.GetString(10),
                        Origin = r.GetString(11),
                        MetaOnly = !r.IsDBNull(12) && r.GetInt32(12) != 0,
                        Sig = r.IsDBNull(13) ? "" : r.GetString(13),
                    };
                    try { d.Tags = JsonSerializer.Deserialize<List<string>>(r.GetString(9)) ?? new List<string>(); }
                    catch { d.Tags = new List<string>(); }
                    _docs[d.DocId] = d;
                    _docOrder.Add(d);
                }
            }
            using (var cmd = _db.CreateCommand())
            {
                cmd.CommandText = "SELECT id, doc_id, chunk_index, text FROM chunks ORDER BY id ASC";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var ch = new KbChunk { Id = r.GetInt64(0), DocId = r.GetString(1), ChunkIndex = r.GetInt32(2), Text = r.GetString(3) };
                    _chunkPos[ch.Id] = _chunks.Count;
                    _chunks.Add(ch);
                }
            }
            _bm25 = KbBm25.Build(_chunks);

            _indexKey = GetMeta("embed_key") ?? "";
            _indexDim = int.TryParse(GetMeta("embed_dim") ?? "0", out int dim) ? dim : 0;
            _indexLabel = GetMeta("embed_label") ?? "";
            _indexModel = GetMeta("embed_model") ?? "";
        }

        void InitProvidersLocked()
        {
            EmbedError = "";
            var ep = _config.Embed.ActiveProfile;
            _embedder = null;
            if (ep != null && ep.Kind != "none")
            {
                try { _embedder = EmbeddingProviderFactory.Create(ep, Paths.Root); }
                catch (Exception ex) { EmbedError = ex.Message; }
            }
            _chat = ChatProviderFactory.Create(_config.Chat.ActiveProfile);
            SyncChatVisionCapability(_chat);
            SyncOcrCapabilityLocked();
            if (_embedder != null && (_embedder.Key == _indexKey || _chunks.Count == 0))
            {
                if (_chunks.Count == 0)
                {
                    _vectors = new List<float[]>();
                    _denseReady = true;
                }
                else
                {
                    LoadVectorsLocked();
                }
            }
            else
            {
                _vectors = null;
                _denseReady = false;
            }
        }

        void LoadVectorsLocked()
        {
            _vectors = null;
            _denseReady = false;
            if (_chunks.Count == 0) { _vectors = new List<float[]>(); _denseReady = true; return; }
            if (_indexDim <= 0) return;
            var arr = new float[_chunks.Count][];
            int found = 0;
            using (var cmd = _db.CreateCommand())
            {
                cmd.CommandText = "SELECT chunk_id, dim, vec FROM embeddings";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    long cid = r.GetInt64(0);
                    int dim = r.GetInt32(1);
                    var blob = (byte[])r.GetValue(2);
                    if (dim != _indexDim || blob.Length != dim * 4) continue;
                    if (!_chunkPos.TryGetValue(cid, out int pos)) continue;
                    arr[pos] = FromBytes(blob);
                    found++;
                }
            }
            if (found == _chunks.Count && arr.All(x => x != null))
            {
                _vectors = arr.ToList();
                _denseReady = true;
            }
        }

        static float[] FromBytes(byte[] b) => MemoryMarshal.Cast<byte, float>(b.AsSpan()).ToArray();
        static byte[] ToBytes(float[] v) => MemoryMarshal.AsBytes(v.AsSpan()).ToArray();

        bool DenseActiveLocked => _denseReady && _embedder != null && _vectors != null && _vectors.Count == _chunks.Count;

        // ───────────────────────── 状态 ─────────────────────────
        public StatusDto GetStatus()
        {
            lock (_gate)
            {
                var ep = _config.Embed.ActiveProfile;
                var cp = _config.Chat.ActiveProfile;
                bool isNone = ep == null || ep.Kind == "none";
                bool embedReady = isNone || _embedder != null;
                bool matched;
                string indexNote;
                if (isNone)
                {
                    matched = true;
                    indexNote = "仅 BM25 关键词检索";
                }
                else if (_embedder == null)
                {
                    matched = false;
                    indexNote = "向量模型不可用：" + EmbedError;
                }
                else if (_chunks.Count == 0)
                {
                    matched = true;
                    indexNote = $"就绪 · {_embedder.Dim} 维（空库）";
                }
                else if (_denseReady && _embedder.Key == _indexKey)
                {
                    matched = true;
                    indexNote = $"索引已匹配 · {_indexDim} 维";
                }
                else if (string.IsNullOrEmpty(_indexKey))
                {
                    matched = false;
                    indexNote = "尚未建立向量索引";
                }
                else
                {
                    matched = false;
                    indexNote = $"需重建索引（索引还是 {(_indexLabel == "" ? _indexDim + " 维" : _indexLabel)}）";
                }

                var providers = new List<ProviderDto>();
                providers.Add(new ProviderDto
                {
                    Label = isNone ? "仅 BM25（无向量）" : (string.IsNullOrEmpty(ep?.Label) ? "内置向量模型" : ep.Label),
                    Kind = "embedding",
                    Base = isNone ? "—" : (_embedder?.BaseText ?? (ep?.Kind == "builtin" ? "ONNX Runtime（已内嵌）" : (ep?.Base ?? "—"))),
                    Model = isNone ? "BM25" : (string.IsNullOrEmpty(ep?.Model) ? (_embedder?.ModelName ?? "") : ep.Model),
                    Ready = embedReady,
                    InUse = true,
                    Note = isNone ? "" : indexNote,
                });
                providers.Add(new ProviderDto
                {
                    Label = cp?.Label ?? "不生成",
                    Kind = "chat",
                    Base = _chat.BaseText,
                    Model = _chat.ModelName,
                    Ready = _chat.Ready,
                    InUse = true,
                    Note = _chat.Note,
                });

                var runtime = new RuntimeDto
                {
                    Online = embedReady,
                    Name = "ONNX Runtime",
                    Detail = "已内嵌 · 无需安装 Python / .NET / Ollama",
                    Model = isNone ? "BM25" : (_embedder?.ModelName ?? ""),
                    WantModel = isNone ? "BM25" : (_embedder?.ModelName ?? ""),
                    Loaded = new List<string>(),
                };
                if (!isNone && _embedder != null) runtime.Loaded.Add(_embedder.ModelName);

                return new StatusDto
                {
                    Runtime = runtime,
                    Providers = providers,
                    Stats = new StatsDto { Docs = _docs.Count, Chunks = _chunks.Count },
                    Kb = new KbInfoDto
                    {
                        Name = KbName,
                        ChunkSize = ChunkSize,
                        ChunkOverlap = ChunkOverlap,
                        TopKDense = TopKDense,
                        TopKSparse = TopKSparse,
                        TopMFinal = TopMFinal,
                    },
                    DataDir = Paths.DataDir,
                    IndexDir = DbPath,
                    EmbedDim = isNone ? 0 : (_embedder?.Dim ?? _indexDim),
                    IndexMatched = matched,
                    IndexNote = indexNote,
                };
            }
        }

        /// <summary>问答模型配置变化时同步「AI 图片识别」能力：配置了问答模型且可用于识图才注册，切回「不生成」则移除。</summary>
        void SyncChatVisionCapability(IChatProvider chat)
        {
            bool ready = chat != null && !(chat is NoneChatProvider) && chat.Ready;
            if (!ready)
            {
                CapabilityHub.Instance.Unregister<IOcrEngine>(ChatVisionOcrEngine.EngineId);
                return;
            }
            _chatVision ??= new ChatVisionOcrEngine(() => { lock (_gate) return _chat; });
            CapabilityHub.Instance.Register(ChatVisionOcrEngine.EngineId, _chatVision);
        }

        WindowsOcrEngine _winOcr;

        /// <summary>按 models.json 的 ocr 配置注册「OCR 识别」专用引擎：本地 Windows OCR 或高精度 OCR 接口（二选一）。</summary>
        void SyncOcrCapabilityLocked()
        {
            CapabilityHub.Instance.Unregister<IOcrEngine>(WindowsOcrEngine.EngineId);
            CapabilityHub.Instance.Unregister<IOcrEngine>(OcrApiEngine.EngineId);
            var ocr = _config.Ocr ?? (_config.Ocr = new OcrConfig());
            if (ocr.UsesApi)
            {
                if (!ocr.ApiReady) return; // 配置不完整：保持未注册，导入时会提示
                CapabilityHub.Instance.Register(OcrApiEngine.EngineId, new OcrApiEngine(ocr.Base, ocr.Key, ocr.Model));
            }
            else
            {
                _winOcr ??= new WindowsOcrEngine();
                CapabilityHub.Instance.Register(WindowsOcrEngine.EngineId, _winOcr);
            }
        }

        /// <summary>保存 OCR 后端配置并立即生效；返回当前状态说明。</summary>
        public string ApplyOcrConfig(OcrConfig ocr)
        {
            lock (_gate)
            {
                _config.Ocr = ocr?.Clone() ?? new OcrConfig();
                ModelConfigStore.Save(_config);
                SyncOcrCapabilityLocked();
            }
            return GetOcrStatusDetail();
        }

        public OcrConfig GetOcrConfig()
        {
            lock (_gate) return (_config.Ocr ?? new OcrConfig()).Clone();
        }

        string GetOcrStatusDetail()
        {
            var o = _config.Ocr ?? new OcrConfig();
            if (o.UsesApi)
                return o.ApiReady ? $"高精度 OCR 接口 · {o.Model}" : "高精度 OCR 接口未配置完整（需填 Base URL 与模型名）";
            return "本地 Windows OCR（系统自带 · 离线）";
        }

        /// <summary>导入页开关状态：OCR 识别（本地/接口）、AI 图片识别（多模态问答模型）、ASR。</summary>
        public (bool OcrReady, bool AiVisionReady, bool AsrReady, string OcrLabel, string AiLabel) GetCapabilityState()
        {
            lock (_gate)
            {
                bool ocr = CapabilityHub.Instance.HasOcrCategory(OcrCategories.Ocr);
                bool ai = CapabilityHub.Instance.HasOcrCategory(OcrCategories.AiVision);
                bool asr = CapabilityHub.Instance.HasAsr;
                var o = _config.Ocr ?? new OcrConfig();
                string ocrLabel;
                if (o.UsesApi) ocrLabel = o.ApiReady ? "高精度 OCR 接口已就绪" : "OCR 接口未配置完整";
                else ocrLabel = ocr ? "本地 Windows OCR 已就绪" : "本地 OCR 不可用";
                string aiLabel = ai ? "多模态问答模型已配置" : "未配置多模态问答模型";
                return (ocr, ai, asr, ocrLabel, aiLabel);
            }
        }

        public KbModelConfig GetModelConfig()
        {
            lock (_gate) return _config;
        }

        /// <summary>应用新的模型配置；返回错误信息（空串=成功）。</summary>
        public string ApplyModelConfig(KbModelConfig cfg)
        {
            ModelConfigStore.Save(cfg);
            lock (_gate)
            {
                var oldEp = _config.Embed.ActiveProfile;
                var newEp = cfg.Embed.ActiveProfile;
                _config = cfg;
                string err = "";
                bool epChanged = !SameProfile(oldEp, newEp);
                if (epChanged)
                {
                    IEmbeddingProvider fresh = null;
                    if (newEp != null && newEp.Kind != "none")
                    {
                        try { fresh = EmbeddingProviderFactory.Create(newEp, Paths.Root); }
                        catch (Exception ex) { err = ex.Message; }
                    }
                    _embedder = fresh;
                    EmbedError = err;
                }
                _chat = ChatProviderFactory.Create(cfg.Chat.ActiveProfile);
                SyncChatVisionCapability(_chat);
                SyncOcrCapabilityLocked();
                if (_embedder != null && (_embedder.Key == _indexKey || _chunks.Count == 0))
                {
                    if (_chunks.Count == 0) { _vectors = new List<float[]>(); _denseReady = true; }
                    else LoadVectorsLocked();
                }
                else
                {
                    _vectors = null;
                    _denseReady = false;
                }
                return EmbedError;
            }
        }

        static bool SameProfile(ModelProfile a, ModelProfile b)
        {
            if (a == null && b == null) return true;
            if (a == null || b == null) return false;
            return a.Id == b.Id && a.Kind == b.Kind && a.Base == b.Base && a.Key == b.Key && a.Model == b.Model
                && a.Dir == b.Dir && a.Dim == b.Dim && a.Pooling == b.Pooling && a.Label == b.Label
                && (a.QueryPrefix ?? "") == (b.QueryPrefix ?? "");
        }

        // ───────────────────────── 文档列表 ─────────────────────────
        public DocsDto GetDocs()
        {
            lock (_gate)
            {
                var onDisk = CollectFiles(Paths.DataDir).Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var inDb = _docOrder.Select(d => d.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var items = _docOrder.Select(d => new DocItemDto
                {
                    Name = d.Name,
                    Type = d.FileType,
                    Size = Human(d.FileSize),
                    Chunks = d.ChunkCount,
                    Created = d.CreatedAt,
                    DocId = d.DocId,
                    Missing = !onDisk.Contains(d.Name) && !OriginalExists(d),
                    Tags = new List<string>(d.Tags),
                    Image = string.IsNullOrEmpty(d.Image) ? null : d.Image,
                    Folder = d.Folder,
                    MetaOnly = d.MetaOnly,
                }).ToList();
                var pending = onDisk.Where(n => !inDb.Contains(n)).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
                return new DocsDto { Items = items, Pending = pending, DataDir = Paths.DataDir };
            }
        }

        /// <summary>按路径导入的文档不在 data 目录里，检查它原来所在的文件/文件夹是否还在。</summary>
        static bool OriginalExists(KbDoc d)
        {
            try
            {
                var root = d.Root ?? "";
                if (root.Length == 0) return false;
                if (File.Exists(root))
                    return string.Equals(Path.GetFileName(root), d.Name, StringComparison.OrdinalIgnoreCase);
                if (Directory.Exists(root))
                {
                    var baseName = Path.GetFileName(root.TrimEnd('\\', '/'));
                    var folder = (d.Folder ?? "").Replace('\\', '/');
                    var sub = folder.Length > baseName.Length && folder.StartsWith(baseName, StringComparison.OrdinalIgnoreCase)
                        ? folder.Substring(baseName.Length).Trim('/')
                        : "";
                    var cand = sub.Length == 0 ? Path.Combine(root, d.Name) : Path.Combine(root, sub.Replace('/', Path.DirectorySeparatorChar), d.Name);
                    return File.Exists(cand);
                }
            }
            catch { }
            return false;
        }

        public static string Human(long n)
        {
            if (n < 1024) return n + "B";
            double v = n;
            foreach (var unit in new[] { "KB", "MB", "GB" })
            {
                v /= 1024;
                if (v < 1024 || unit == "GB") return v.ToString("0.0") + unit;
            }
            return v.ToString("0.0") + "GB";
        }

        static readonly HashSet<string> ScanSkipDirs = new(StringComparer.OrdinalIgnoreCase)
        {
            "node_modules", ".git", "__pycache__", ".venv", "venv", "index", "lib", "logs",
        };

        /// <summary>工作台自己存放在 data 目录里的状态文件（待办、模型配置、数据库、日志等），不是知识库文档。</summary>
        static bool IsAppStateFile(string name)
        {
            if (string.IsNullOrEmpty(name)) return true;
            if (name.StartsWith("~$") || name.StartsWith(".")) return true;
            return name.Equals("todos.json", StringComparison.OrdinalIgnoreCase)
                || name.Equals("native.json", StringComparison.OrdinalIgnoreCase)
                || name.Equals("models.json", StringComparison.OrdinalIgnoreCase)
                || name.Equals("api.json", StringComparison.OrdinalIgnoreCase)
                || name.Equals("ui.json", StringComparison.OrdinalIgnoreCase)
                || name.Equals("inbox.json", StringComparison.OrdinalIgnoreCase)
                || name.Equals("inbox.example.json", StringComparison.OrdinalIgnoreCase)
                || name.Equals("inbox.schema.json", StringComparison.OrdinalIgnoreCase)
                || name.Equals("widget_state.json", StringComparison.OrdinalIgnoreCase)
                || name.Equals("app_config.json", StringComparison.OrdinalIgnoreCase)
                || name.Equals("app.log", StringComparison.OrdinalIgnoreCase)
                || name.Equals("debug.log", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("kb.sqlite", StringComparison.OrdinalIgnoreCase);
        }

        public static List<string> CollectFiles(string root)
        {
            var res = new List<string>();
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return res;
            try
            {
                foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(root, f);
                    var parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (parts.Any(IsSkippedDirName)) continue;
                    if (IsAppStateFile(Path.GetFileName(f))) continue;
                    var ext = KbExtractor.NormalizeExt(Path.GetExtension(f));
                    if (KbExtractor.SupportedExt.Contains(ext)) res.Add(f);
                }
            }
            catch { }
            res.Sort(StringComparer.OrdinalIgnoreCase);
            return res;
        }

        public JsonObject GetFolders()
        {
            lock (_gate)
            {
                var counts = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var d in _docOrder)
                {
                    var f = (d.Folder ?? "").Trim();
                    if (f.Length == 0) f = "未分类";
                    counts.TryGetValue(f, out int c);
                    counts[f] = c + 1;
                }
                return PairsToJson("folders", counts);
            }
        }

        public JsonObject GetTags()
        {
            lock (_gate)
            {
                var counts = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var d in _docOrder)
                    foreach (var t in d.Tags)
                    {
                        counts.TryGetValue(t, out int c);
                        counts[t] = c + 1;
                    }
                return PairsToJson("tags", counts);
            }
        }

        static JsonObject PairsToJson(string key, Dictionary<string, int> counts)
        {
            var arr = new JsonArray();
            foreach (var kv in counts.OrderByDescending(x => x.Value).ThenBy(x => x.Key, StringComparer.Ordinal))
                arr.Add(new JsonArray(JsonValue.Create(kv.Key), JsonValue.Create(kv.Value)));
            return new JsonObject { [key] = arr };
        }

        public JsonObject TagsUpdate(List<string> docIds, List<string> tags, string op)
        {
            tags = (tags ?? new List<string>()).Select(t => (t ?? "").Trim()).Where(t => t.Length > 0).Distinct().ToList();
            docIds ??= new List<string>();
            if (docIds.Count == 0 || (op != "set" && tags.Count == 0)) throw new ArgumentException("缺少 doc_ids 或 tags");
            lock (_gate)
            {
                foreach (var id in docIds)
                {
                    if (!_docs.TryGetValue(id, out var d)) continue;
                    if (op == "add")
                    {
                        foreach (var t in tags) if (!d.Tags.Contains(t)) d.Tags.Add(t);
                    }
                    else if (op == "remove") d.Tags = d.Tags.Where(t => !tags.Contains(t)).ToList();
                    else if (op == "set") d.Tags = new List<string>(tags);
                    using var cmd = _db.CreateCommand();
                    cmd.CommandText = "UPDATE docs SET tags=$t, updated_at=$u WHERE doc_id=$id";
                    cmd.Parameters.AddWithValue("$t", JsonSerializer.Serialize(d.Tags));
                    cmd.Parameters.AddWithValue("$u", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                    cmd.Parameters.AddWithValue("$id", id);
                    cmd.ExecuteNonQuery();
                }
            }
            return GetTags();
        }

        // ───────────────────────── 检索 ─────────────────────────
        public SearchDto Search(string q, int top, string folder)
        {
            q = (q ?? "").Trim();
            if (q.Length == 0) return new SearchDto();
            int want = Math.Max(top, 1);
            float[] qv = null;
            IEmbeddingProvider embedder;
            lock (_gate)
            {
                embedder = DenseActiveLocked ? _embedder : null;
            }
            if (embedder != null)
            {
                try { qv = Task.Run(() => embedder.EmbedQuery(q)[0]).GetAwaiter().GetResult(); }
                catch { qv = null; }
            }
            lock (_gate)
            {
                var sparse = _bm25.Search(KbTokenizer.Tokenize(q), TopKSparse);
                var dense = new List<(int pos, double score)>();
                if (qv != null && DenseActiveLocked && qv.Length == _indexDim)
                    dense = DenseTopLocked(qv, TopKDense);

                var fused = FuseLocked(dense, sparse, 30);
                IEnumerable<(int pos, double score)> seq = fused.Take(Math.Max(want * 5, 25));
                if (!string.IsNullOrEmpty(folder))
                {
                    seq = seq.Where(x =>
                    {
                        var doc = _docs.TryGetValue(_chunks[x.pos].DocId, out var d) ? d : null;
                        return doc != null && (doc.Folder ?? "").StartsWith(folder, StringComparison.Ordinal);
                    });
                }
                var hits = new List<HitDto>();
                foreach (var (pos, score) in seq.Take(want))
                {
                    var ch = _chunks[pos];
                    _docs.TryGetValue(ch.DocId, out var doc);
                    var content = ch.Text ?? "";
                    if (content.Length > 1200) content = content.Substring(0, 1200);
                    hits.Add(new HitDto
                    {
                        Doc = doc?.Name ?? "",
                        Chunk = ch.ChunkIndex,
                        Score = Math.Round(score, 4),
                        Content = content,
                        Folder = doc?.Folder ?? "",
                        Image = string.IsNullOrEmpty(doc?.Image) ? null : doc.Image,
                    });
                }
                return new SearchDto { Hits = hits };
            }
        }

        List<(int pos, double score)> DenseTopLocked(float[] qv, int topK)
        {
            int n = _vectors.Count;
            var scores = new double[n];
            for (int i = 0; i < n; i++)
            {
                var v = _vectors[i];
                if (v == null) continue;
                double s = 0;
                for (int k = 0; k < qv.Length; k++) s += v[k] * (double)qv[k];
                scores[i] = s;
            }
            var idx = Enumerable.Range(0, n).OrderByDescending(i => scores[i]).Take(topK).ToList();
            return idx.Select(i => (i, scores[i])).ToList();
        }

        List<(int pos, double score)> FuseLocked(List<(int pos, double score)> dense, List<(int pos, double score)> sparse, int topK)
        {
            if (dense.Count == 0 && sparse.Count == 0) return new List<(int, double)>();
            static Dictionary<int, double> Norm(List<(int pos, double score)> list)
            {
                var map = new Dictionary<int, double>();
                if (list.Count == 0) return map;
                double min = list.Min(x => x.score), max = list.Max(x => x.score);
                double range = max - min;
                foreach (var (pos, s) in list)
                    map[pos] = range > 0 ? (s - min) / range : 1.0;
                return map;
            }
            var dn = Norm(dense);
            var sn = Norm(sparse);
            var dRank = new Dictionary<int, int>();
            for (int i = 0; i < dense.Count; i++) dRank[dense[i].pos] = i + 1;
            var sRank = new Dictionary<int, int>();
            for (int i = 0; i < sparse.Count; i++) sRank[sparse[i].pos] = i + 1;

            var all = new HashSet<int>(dn.Keys);
            all.UnionWith(sn.Keys);
            const double dw = 0.9, k = 60.0;
            var rows = new List<(int pos, double score, double rrf)>();
            foreach (var pos in all)
            {
                dn.TryGetValue(pos, out double d); sn.TryGetValue(pos, out double s);
                double score = dw * d + (1 - dw) * s;
                double rrf = 0;
                if (dRank.TryGetValue(pos, out int dr)) rrf += 1.0 / (k + dr);
                if (sRank.TryGetValue(pos, out int sr)) rrf += 1.0 / (k + sr);
                rows.Add((pos, score, rrf));
            }
            rows.Sort((a, b) =>
            {
                int c = b.score.CompareTo(a.score);
                if (c != 0) return c;
                c = b.rrf.CompareTo(a.rrf);
                if (c != 0) return c;
                int ar = dRank.TryGetValue(a.pos, out int x) ? x : int.MaxValue;
                int br = dRank.TryGetValue(b.pos, out int y) ? y : int.MaxValue;
                c = ar.CompareTo(br);
                if (c != 0) return c;
                ar = sRank.TryGetValue(a.pos, out x) ? x : int.MaxValue;
                br = sRank.TryGetValue(b.pos, out y) ? y : int.MaxValue;
                c = ar.CompareTo(br);
                if (c != 0) return c;
                return _chunks[a.pos].Id.CompareTo(_chunks[b.pos].Id);
            });
            var res = new List<(int, double)>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var r in rows)
            {
                var text = _chunks[r.pos].Text ?? "";
                if (!seen.Add(text)) continue;
                res.Add((r.pos, r.score));
                if (res.Count >= topK) break;
            }
            return res;
        }

        public async Task<AskDto> AskAsync(string q, int top, string folder, CancellationToken ct = default)
        {
            q = (q ?? "").Trim();
            if (q.Length == 0) throw new ArgumentException("empty query");
            var search = Search(q, top, folder);
            if (search.Hits.Count == 0)
                return new AskDto { Answer = "知识库里没找到相关内容喵", Hits = search.Hits };

            IChatProvider chat;
            lock (_gate) chat = _chat;
            if (chat is NoneChatProvider || !chat.Ready)
            {
                return new AskDto
                {
                    Answer = $"当前没有配置问答模型，默认只返回检索片段（共 {search.Hits.Count} 条，见下方）。\n需要直接生成回答时，可到「设置 → 模型」选择本机 Ollama 模型，或填写 OpenAI 兼容接口。",
                    Hits = search.Hits,
                };
            }
            var ctx = string.Join("\n\n", search.Hits.Select((h, i) =>
                $"[{i + 1}] 《{h.Doc}》" + (string.IsNullOrEmpty(h.Folder) ? "" : $"（来源：{h.Folder}）") + $" 片段#{h.Chunk}\n{h.Content}"));
            try
            {
                var answer = await chat.ChatAsync(SystemPrompt, $"【资料片段】\n{ctx}\n\n【问题】\n{q}", ct).ConfigureAwait(false);
                return new AskDto { Answer = answer, Hits = search.Hits };
            }
            catch (Exception ex)
            {
                return new AskDto { Answer = "[生成失败] " + ex.Message + "\n检索片段仍显示在下方，可先看片段。", Hits = search.Hits };
            }
        }

        // ───────────────────────── 导入 / 入库 ─────────────────────────
        /// <summary>解析导入选项里的图片识别方式：OCR 识别与 AI 图片识别互斥，未开启则返回 null。</summary>
        IOcrEngine ResolveImageEngine(ImportOptions opt, string ext)
        {
            if (opt == null) return null;
            if (opt.UseOcr && opt.UseAiVision)
                throw new ArgumentException("「OCR 识别」与「AI 图片识别」互斥，只能开启其中一种");
            if (opt.UseOcr)
            {
                var ocr = CapabilityHub.Instance.FindOcr(ext, OcrCategories.Ocr);
                if (ocr != null) return ocr;
                var o = _config.Ocr ?? new OcrConfig();
                if (o.UsesApi)
                    throw new InvalidOperationException("OCR 识别未就绪：高精度 OCR 接口未配置完整，请到「设置 → OCR 识别」填写 Base URL 与模型名");
                throw new InvalidOperationException("OCR 识别未就绪：没有可用的 OCR 引擎（请在「设置 → OCR 识别」检查后端配置）");
            }
            if (opt.UseAiVision)
            {
                return CapabilityHub.Instance.FindOcr(ext, OcrCategories.AiVision)
                    ?? throw new InvalidOperationException("AI 图片识别未就绪：未配置支持图片输入的多模态问答模型（请到「设置 → 模型」配置）");
            }
            return null;
        }

        // ───────────────────────── 入库参数指纹（同名重新导入时判断是否变化） ─────────────────────────
        /// <summary>只有 PDF / 图片 / 音频 这类「识别参数会影响入库结果」的文档才记录指纹。</summary>
        static bool IsSigType(KbDoc d)
        {
            if (d == null) return false;
            var t = (d.FileType ?? "").ToLowerInvariant();
            return t == "pdf" || KbExtractor.ImageExt.Contains(t) || KbExtractor.AudioExt.Contains(t);
        }

        /// <summary>当前识别方式对应的引擎标识与可读名称（换后端或换模型会得到不同的 key）。</summary>
        (string key, string label) ImageEngineIdentity(ImportOptions opt, IOcrEngine engine)
        {
            if (opt.UseOcr && engine != null && engine.Id == OcrApiEngine.EngineId)
            {
                string model;
                lock (_gate) model = (_config.Ocr ?? new OcrConfig()).Model ?? "";
                return ("ocr-api:" + model, $"高精度 OCR 接口（{model}）");
            }
            if (opt.UseAiVision)
            {
                string id = "", label = "";
                lock (_gate)
                {
                    var p = _config.Chat?.ActiveProfile;
                    if (p != null)
                    {
                        id = p.Id ?? "";
                        label = string.IsNullOrWhiteSpace(p.Label) ? p.Model : p.Label;
                    }
                }
                if (string.IsNullOrWhiteSpace(label)) label = "多模态问答模型";
                return ("chat-vision:" + id, $"AI 图片识别（{label}）");
            }
            return (engine?.Id ?? "", engine?.DisplayName ?? "");
        }

        static string PdfSigLabel(string engineLabel, List<int> pages, int scannedCount)
        {
            var ps = (pages ?? new List<int>()).Where(x => x > 0).Distinct().OrderBy(x => x).ToList();
            if (ps.Count == 0) return $"{engineLabel} · 未识别任何扫描页";
            if (scannedCount > 0 && ps.Count >= scannedCount) return $"{engineLabel} · 全部扫描页（{scannedCount} 页）";
            return $"{engineLabel} · 第{ImportSig.Compress(ps)}页";
        }

        /// <summary>按导入选项与 PDF 类型分析结果生成计划指纹（识别页取「选中且属于扫描页」的页码）。</summary>
        ImportSig BuildPdfSig(long size, PdfAnalysis analysis, ImportOptions opt)
        {
            var sig = new ImportSig { Kind = "pdf", Size = size };
            bool recogOn = opt.UseOcr || opt.UseAiVision;
            if (analysis.ScannedCount == 0)
            {
                sig.Mode = "text";
                sig.Label = "文本型 PDF（直接抽取文字层）";
                return sig;
            }
            if (!recogOn)
            {
                sig.Mode = "none";
                sig.Label = analysis.IsScanned ? "未识别（仅文件名/格式）" : "未识别扫描页（仅入库文本页）";
                return sig;
            }
            var engine = ResolveImageEngine(opt, "png");
            var (key, label) = ImageEngineIdentity(opt, engine);
            var scanPages = analysis.ScannedPages;
            var selected = scanPages;
            if (!string.IsNullOrWhiteSpace(opt.ScanPages))
            {
                var range = KbExtractor.ParsePageRange(opt.ScanPages, analysis.PageCount);
                selected = scanPages.Where(i => range.Contains(i + 1)).ToList();
            }
            sig.Mode = opt.UseOcr ? "ocr" : "ai";
            sig.EngineKey = key;
            sig.EngineLabel = label;
            sig.Pages = selected.Select(i => i + 1).OrderBy(x => x).ToList();
            sig.Label = PdfSigLabel(label, sig.Pages, analysis.ScannedCount);
            return sig;
        }

        ImportSig BuildImageSig(ImportOptions opt, string ext, long size)
        {
            var engine = ResolveImageEngine(opt, ext);
            var (key, label) = ImageEngineIdentity(opt, engine);
            return new ImportSig
            {
                Kind = "img",
                Size = size,
                Mode = opt.UseOcr ? "ocr" : "ai",
                EngineKey = key,
                EngineLabel = label,
                Label = label,
            };
        }

        static ImportSig BuildAudioSig(string ext, long size)
        {
            var asr = CapabilityHub.Instance.FindTranscriber(ext);
            var label = asr != null ? $"ASR 转写（{asr.DisplayName}）" : "ASR 转写";
            return new ImportSig
            {
                Kind = "audio",
                Size = size,
                Mode = "asr",
                EngineKey = asr?.Id ?? "",
                EngineLabel = asr?.DisplayName ?? "",
                Label = label,
            };
        }

        static JsonObject ConflictItem(string name, string path, string change, ImportSig oldSig, ImportSig plan)
        {
            var o = new JsonObject
            {
                ["name"] = name,
                ["change"] = change ?? "",
                ["new"] = plan?.Label ?? "",
                ["old"] = oldSig?.Label ?? "",
            };
            if (!string.IsNullOrEmpty(path)) o["path"] = path;
            return o;
        }

        async Task<KbDoc> IngestDocumentAsync(string fileName, byte[] data, string folder, string root, string origin, ImportOptions opt, IProgress<string> progress, PdfImportReport report, CancellationToken ct)
        {
            var ext = KbExtractor.NormalizeExt(Path.GetExtension(fileName));
            if (!KbExtractor.SupportedExt.Contains(ext))
                throw new NotSupportedException($"暂不支持 .{ext} 格式");
            if (ext == "pdf")
                return await IngestPdfAsync(fileName, data, folder, root, origin, opt ?? new ImportOptions(), progress, report, ct).ConfigureAwait(false);
            var text = await Task.Run(() => KbExtractor.Extract(data, ext), ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text))
                throw new InvalidOperationException("文件里没有可提取的文字（可能是扫描件或空文件）");
            return await IngestTextAsync(fileName, ext, text, data.Length, folder, root, origin, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// PDF 入库：先检测类型（文本型 / 扫描型 / 混合型）。文本页直接抽取；无文本层的页在开启 OCR / AI 图片识别时
        /// 按「扫描页范围」逐页栅格化后识别（单页失败跳过继续）；未开启识别时整本扫描件按「仅文件名/格式」入库（之后开启识别同名重新导入可自动替换），
        /// 混合型只入库文本页并记录被跳过的扫描页。
        /// </summary>
        async Task<KbDoc> IngestPdfAsync(string fileName, byte[] data, string folder, string root, string origin, ImportOptions opt, IProgress<string> progress, PdfImportReport report, CancellationToken ct)
        {
            var analysis = await Task.Run(() => KbExtractor.AnalyzePdf(data), ct).ConfigureAwait(false);
            if (analysis.PageCount == 0) throw new InvalidOperationException("PDF 没有可读取的页面");
            report ??= new PdfImportReport();
            report.Kind = analysis.Kind;
            report.Pages = analysis.PageCount;
            var sig = BuildPdfSig(data.Length, analysis, opt);
            var texts = new List<string>(analysis.PageTexts);
            bool recogOn = opt.UseOcr || opt.UseAiVision;
            if (analysis.ScannedCount > 0)
            {
                if (!recogOn)
                {
                    if (analysis.IsScanned)
                    {
                        // 整本扫描件且未开识别：按「其他格式」同一规则入库（只记文件名/格式/大小/页数），不报错
                        report.MetaFallback = true;
                        report.Skipped.AddRange(analysis.ScannedPages.Select(i => i + 1));
                        var meta = $"文件名：{fileName}\n格式：.pdf\n大小：{Human(data.Length)}\n页数：{analysis.PageCount}（全部为扫描页，未识别正文）\n"
                                 + "说明：扫描型 PDF，未勾选「OCR 识别」或「AI 图片识别」，仅记录文件名和格式；勾选识别后重新导入同名文件会自动替换为识别正文。";
                        return await IngestTextAsync(fileName, "pdf", meta, data.Length, folder, root, origin, ct, metaOnly: true, replaceMetaPdf: true, sig: sig.ToJson()).ConfigureAwait(false);
                    }
                    // 混合型且未开识别：只入库有文本层的页，扫描页跳过并明确记录
                    report.Skipped.AddRange(analysis.ScannedPages.Select(i => i + 1));
                }
                else
                {
                    var engine = ResolveImageEngine(opt, "png");
                    var scanPages = analysis.ScannedPages;
                    var selected = scanPages;
                    if (!string.IsNullOrWhiteSpace(opt.ScanPages))
                    {
                        var range = KbExtractor.ParsePageRange(opt.ScanPages, analysis.PageCount);
                        selected = scanPages.Where(i => range.Contains(i + 1)).ToList();
                        report.Skipped.AddRange(scanPages.Where(i => !range.Contains(i + 1)).Select(i => i + 1));
                        if (selected.Count == 0 && analysis.IsScanned)
                        {
                            // 范围没选中任何扫描页：按未识别处理为仅文件名条目，之后调整范围重新导入可替换
                            report.MetaFallback = true;
                            var meta = $"文件名：{fileName}\n格式：.pdf\n大小：{Human(data.Length)}\n页数：{analysis.PageCount}（扫描页范围「{opt.ScanPages}」未选中任何扫描页，未识别正文）\n"
                                     + "说明：扫描型 PDF，当前页范围未覆盖任何扫描页，仅记录文件名和格式；调整扫描页范围后重新导入同名文件会自动替换。";
                            return await IngestTextAsync(fileName, "pdf", meta, data.Length, folder, root, origin, ct, metaOnly: true, replaceMetaPdf: true, sig: sig.ToJson()).ConfigureAwait(false);
                        }
                    }
                    var action = opt.UseOcr ? "OCR 识别" : "AI 图片识别";
                    for (int k = 0; k < selected.Count; k++)
                    {
                        int pageIndex = selected[k];
                        ct.ThrowIfCancellationRequested();
                        progress?.Report($"{fileName}：第 {pageIndex + 1}/{analysis.PageCount} 页 {action}（{k + 1}/{selected.Count}）…");
                        try
                        {
                            var png = await PdfRasterizer.RenderPagePngAsync(origin, pageIndex, 1800, ct).ConfigureAwait(false);
                            var r = await engine.RecognizeAsync(new OcrRequest
                            {
                                Data = png,
                                Mime = "image/png",
                                PageFrom = pageIndex + 1,
                                Language = "zh+en",
                            }, null, ct).ConfigureAwait(false);
                            if (!r.Ok) throw new InvalidOperationException(string.IsNullOrWhiteSpace(r.Error) ? "未识别出文字" : r.Error);
                            var t = JoinBlocks(r.Blocks);
                            if (string.IsNullOrWhiteSpace(t)) throw new InvalidOperationException("未识别出文字");
                            texts[pageIndex] = t;
                            report.Recognized.Add(pageIndex + 1);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            // 单页失败不拖垮整份 PDF：记录失败页，继续识别其余页
                            report.Failed.Add(pageIndex + 1);
                            report.LastError = $"第 {pageIndex + 1} 页：{ex.Message}";
                            progress?.Report($"{fileName}：第 {pageIndex + 1} 页识别失败（{ex.Message}），跳过并继续其余页…");
                        }
                    }
                    if (selected.Count > 0 && report.Recognized.Count == 0)
                        throw new InvalidOperationException($"扫描页识别全部失败（共 {report.Failed.Count} 页）：{report.LastError}");
                    // 指纹只记录真正识别成功的页：有页失败时，同名同参数重新导入会因「新增了未识别页」而提示重新识别
                    sig.Pages = report.Recognized.Where(x => x > 0).Distinct().OrderBy(x => x).ToList();
                    sig.Label = PdfSigLabel(sig.EngineLabel, sig.Pages, analysis.ScannedCount);
                }
            }
            var text = string.Join("\n\n", texts.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()));
            if (string.IsNullOrWhiteSpace(text))
                throw new InvalidOperationException("PDF 没有可提取的文字");
            // 同名旧条目若是「扫描型未识别」留下的仅文件名条目，这里会顺带替换掉
            return await IngestTextAsync(fileName, "pdf", text, data.Length, folder, root, origin, ct, replaceMetaPdf: true, sig: sig.ToJson()).ConfigureAwait(false);
        }

        /// <summary>其他不支持的格式：只记录文件名、格式与大小，不解析内容（meta_only）。</summary>
        async Task<KbDoc> IngestMetaOnlyAsync(string path, string folder, string root, string origin, CancellationToken ct)
        {
            var name = Path.GetFileName(path);
            var ext = KbExtractor.NormalizeExt(Path.GetExtension(name));
            long size = 0;
            try { size = new FileInfo(path).Length; } catch { }
            var text = $"文件名：{name}\n格式：.{(ext.Length == 0 ? "未知" : ext)}\n大小：{Human(size)}\n说明：仅记录文件名和格式，未解析文件内容。";
            return await IngestTextAsync(name, ext, text, size, folder, root, origin, ct, metaOnly: true).ConfigureAwait(false);
        }

        /// <summary>把已经抽取 / 识别好的文本切块、向量化并入库；普通文档、OCR 图片、ASR 音频共用此路径。</summary>
        async Task<KbDoc> IngestTextAsync(string fileName, string fileType, string text, long fileSize, string folder, string root, string origin, CancellationToken ct, bool metaOnly = false, bool replaceMetaPdf = false, string sig = null)
        {
            var pieces = KbChunker.Chunk(text, ChunkSize, ChunkOverlap);
            if (pieces.Count == 0) throw new InvalidOperationException("切块结果为空");

            IEmbeddingProvider embedder;
            bool dense;
            lock (_gate)
            {
                embedder = DenseActiveLocked ? _embedder : null;
                dense = embedder != null;
            }
            float[][] vecs = null;
            if (dense)
            {
                vecs = await Task.Run(() => embedder.Embed(pieces), ct).ConfigureAwait(false);
            }

            lock (_gate)
            {
                // 若入库期间向量模型被切换，放弃这批向量（之后可重建）
                bool freshIndex = false;
                if (vecs != null)
                {
                    if (!_denseReady || !ReferenceEquals(embedder, _embedder))
                        vecs = null;
                    else if (_embedder.Key != _indexKey)
                    {
                        // 全新空库：第一篇文档直接建立索引标识，无需再手动重建
                        if (_chunks.Count == 0) freshIndex = true;
                        else vecs = null;
                    }
                }

                var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                var doc = new KbDoc
                {
                    DocId = Guid.NewGuid().ToString(),
                    Name = fileName,
                    FileType = fileType,
                    FileSize = fileSize,
                    ChunkCount = pieces.Count,
                    CreatedAt = now,
                    UpdatedAt = now,
                    Folder = folder ?? "",
                    Root = root ?? "",
                    Origin = origin ?? "",
                    MetaOnly = metaOnly,
                    Sig = sig ?? "",
                };
                using var tx = _db.BeginTransaction();
                // 扫描型 PDF 之前只按「仅文件名/格式」入库过：同名重新识别（或文件已变化）时替换那条旧条目
                KbDoc prevMeta = null;
                if (replaceMetaPdf)
                    prevMeta = _docOrder.FirstOrDefault(x => x.MetaOnly
                        && string.Equals(x.FileType, "pdf", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(x.Name, fileName, StringComparison.OrdinalIgnoreCase));
                if (prevMeta != null)
                {
                    using (var cmd = _db.CreateCommand())
                    {
                        cmd.Transaction = tx;
                        cmd.CommandText = "DELETE FROM embeddings WHERE chunk_id IN (SELECT id FROM chunks WHERE doc_id=$d)";
                        cmd.Parameters.AddWithValue("$d", prevMeta.DocId);
                        cmd.ExecuteNonQuery();
                    }
                    using (var cmd = _db.CreateCommand())
                    {
                        cmd.Transaction = tx;
                        cmd.CommandText = "DELETE FROM chunks WHERE doc_id=$d";
                        cmd.Parameters.AddWithValue("$d", prevMeta.DocId);
                        cmd.ExecuteNonQuery();
                    }
                    using (var cmd = _db.CreateCommand())
                    {
                        cmd.Transaction = tx;
                        cmd.CommandText = "DELETE FROM docs WHERE doc_id=$d";
                        cmd.Parameters.AddWithValue("$d", prevMeta.DocId);
                        cmd.ExecuteNonQuery();
                    }
                }
                using (var cmd = _db.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = @"INSERT INTO docs(doc_id,name,file_type,file_size,chunk_count,created_at,updated_at,folder,root,tags,image,origin,meta_only,sig)
VALUES($id,$name,$type,$size,$chunks,$created,$updated,$folder,$root,'[]','',$origin,$meta,$sig)";
                    cmd.Parameters.AddWithValue("$id", doc.DocId);
                    cmd.Parameters.AddWithValue("$name", doc.Name);
                    cmd.Parameters.AddWithValue("$type", doc.FileType);
                    cmd.Parameters.AddWithValue("$size", doc.FileSize);
                    cmd.Parameters.AddWithValue("$chunks", doc.ChunkCount);
                    cmd.Parameters.AddWithValue("$created", doc.CreatedAt);
                    cmd.Parameters.AddWithValue("$updated", doc.UpdatedAt);
                    cmd.Parameters.AddWithValue("$folder", doc.Folder);
                    cmd.Parameters.AddWithValue("$root", doc.Root);
                    cmd.Parameters.AddWithValue("$origin", doc.Origin);
                    cmd.Parameters.AddWithValue("$meta", doc.MetaOnly ? 1 : 0);
                    cmd.Parameters.AddWithValue("$sig", doc.Sig ?? "");
                    cmd.ExecuteNonQuery();
                }

                var newChunks = new List<KbChunk>(pieces.Count);
                using (var cmd = _db.CreateCommand())
                {
                    cmd.Transaction = tx;
                    var pD = cmd.Parameters.Add("$d", SqliteType.Text);
                    var pI = cmd.Parameters.Add("$i", SqliteType.Integer);
                    var pT = cmd.Parameters.Add("$t", SqliteType.Text);
                    var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
                    for (int i = 0; i < pieces.Count; i++)
                    {
                        cmd.CommandText = "INSERT INTO chunks(doc_id,chunk_index,text) VALUES($d,$i,$t); SELECT last_insert_rowid();";
                        pD.Value = doc.DocId; pI.Value = i; pT.Value = pieces[i];
                        var idObj = cmd.ExecuteScalar();
                        long cid = Convert.ToInt64(idObj);
                        newChunks.Add(new KbChunk { Id = cid, DocId = doc.DocId, ChunkIndex = i, Text = pieces[i] });
                    }
                }
                if (vecs != null)
                {
                    using var cmd = _db.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "INSERT OR REPLACE INTO embeddings(chunk_id,dim,vec) VALUES($c,$d,$v)";
                    var pC = cmd.Parameters.Add("$c", SqliteType.Integer);
                    var pD = cmd.Parameters.Add("$d", SqliteType.Integer);
                    var pV = cmd.Parameters.Add("$v", SqliteType.Blob);
                    for (int i = 0; i < newChunks.Count; i++)
                    {
                        pC.Value = newChunks[i].Id; pD.Value = vecs[i].Length; pV.Value = ToBytes(vecs[i]);
                        cmd.ExecuteNonQuery();
                    }
                }
                if (freshIndex)
                {
                    SetMeta("embed_key", _embedder.Key, tx);
                    SetMeta("embed_dim", vecs[0].Length.ToString(), tx);
                    SetMeta("embed_label", _embedder.Label, tx);
                    SetMeta("embed_model", _embedder.ModelName, tx);
                }
                tx.Commit();

                if (prevMeta != null)
                {
                    // 替换过旧条目：整库内存结构按数据库重建（沿用 DeleteDocAsync 的做法），避免分块下标与向量错位
                    var needVectors = _denseReady;
                    var oldKey = _indexKey;
                    LoadMemoryLocked();
                    _indexKey = oldKey;
                    if (needVectors && _embedder != null && _embedder.Key == _indexKey)
                    {
                        if (_chunks.Count == 0) { _vectors = new List<float[]>(); _denseReady = true; }
                        else LoadVectorsLocked();
                    }
                    return _docs.TryGetValue(doc.DocId, out var replaced) ? replaced : doc;
                }

                if (freshIndex)
                {
                    _indexKey = _embedder.Key;
                    _indexDim = vecs[0].Length;
                    _indexLabel = _embedder.Label;
                    _indexModel = _embedder.ModelName;
                }
                _docs[doc.DocId] = doc;
                _docOrder.Add(doc);
                foreach (var ch in newChunks)
                {
                    _chunkPos[ch.Id] = _chunks.Count;
                    _chunks.Add(ch);
                }
                if (vecs != null && _vectors != null)
                {
                    _vectors.AddRange(vecs);
                }
                _bm25 = KbBm25.Build(_chunks);
                return doc;
            }
        }

        /// <summary>图片识别：按导入选项走「OCR 识别」或「AI 图片识别」（互斥）→ 文本 → 入库。</summary>
        async Task<KbDoc> IngestImageWithOcrAsync(string path, string folder, string root, ImportOptions opt, CancellationToken ct)
        {
            var ext = KbExtractor.NormalizeExt(Path.GetExtension(path));
            var ocr = ResolveImageEngine(opt, ext)
                      ?? throw new InvalidOperationException("未开启「OCR 识别」或「AI 图片识别」开关，图片不会入库");
            var r = await ocr.RecognizeAsync(new OcrRequest { FilePath = path, Language = "zh+en" }, null, ct).ConfigureAwait(false);
            if (!r.Ok) throw new InvalidOperationException("图片识别失败：" + r.Error);
            var text = JoinBlocks(r.Blocks);
            if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException("图片未识别出文字");
            var size = new FileInfo(path).Length;
            var sig = BuildImageSig(opt, ext, size);
            return await IngestTextAsync(Path.GetFileName(path), ext, text, size, folder, root, path, ct, sig: sig.ToJson()).ConfigureAwait(false);
        }

        /// <summary>ASR 能力：音频 / 视频 → 带时间戳的文本 → 入库。只有已注册对应扩展名的 ITranscriber 才能走通。</summary>
        async Task<KbDoc> IngestAudioWithAsrAsync(string path, string folder, string root, CancellationToken ct)
        {
            var ext = KbExtractor.NormalizeExt(Path.GetExtension(path));
            var asr = CapabilityHub.Instance.FindTranscriber(ext)
                      ?? throw new InvalidOperationException($"未找到支持 .{ext} 的 ASR 能力模块");
            var r = await asr.TranscribeAsync(new TranscribeRequest { FilePath = path, Language = "auto" }, null, null, ct).ConfigureAwait(false);
            if (!r.Ok) throw new InvalidOperationException("ASR 失败：" + r.Error);
            var lines = (r.Segments ?? new List<TranscriptSegment>())
                .Where(s => s != null && !string.IsNullOrWhiteSpace(s.Text))
                .Select(s => $"[{FmtClock(s.StartMs)}] {s.Text.Trim()}");
            var text = string.Join("\n", lines);
            if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException("ASR 未识别出文字");
            var size = new FileInfo(path).Length;
            var sig = BuildAudioSig(ext, size);
            return await IngestTextAsync(Path.GetFileName(path), ext, text, size, folder, root, path, ct, sig: sig.ToJson()).ConfigureAwait(false);
        }

        static string JoinBlocks(List<ContentBlock> blocks) =>
            string.Join("\n\n", (blocks ?? new List<ContentBlock>())
                .Where(b => b != null && !string.IsNullOrWhiteSpace(b.Text))
                .Select(b => b.Text.Trim()));

        /// <summary>把 PDF 导入明细并入结果条目（类型 / 页数 / 已识别·未识别·失败页 / 说明）。</summary>
        static void AppendPdfInfo(JsonObject item, PdfImportReport r)
        {
            if (item == null || r == null || string.IsNullOrEmpty(r.Kind)) return;
            item["pdf"] = r.Kind;
            item["pages"] = r.Pages;
            if (r.Recognized.Count > 0) item["recognized_pages"] = ToIntArray(r.Recognized);
            if (r.Skipped.Count > 0) item["skipped_pages"] = ToIntArray(r.Skipped);
            if (r.Failed.Count > 0) item["failed_pages"] = ToIntArray(r.Failed);
            var note = r.Note();
            if (!string.IsNullOrWhiteSpace(note)) item["note"] = note;
        }

        static JsonArray ToIntArray(List<int> xs)
        {
            var a = new JsonArray();
            foreach (var x in xs) a.Add((JsonNode)x);
            return a;
        }

        static string FmtClock(double ms)
        {
            var t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
            return t.TotalHours >= 1 ? t.ToString(@"hh\:mm\:ss") : t.ToString(@"mm\:ss");
        }

        static (string folder, string root) FolderOf(string file, List<string> roots)
        {
            foreach (var r in roots)
            {
                if (Directory.Exists(r))
                {
                    var full = Path.GetFullPath(r).TrimEnd('\\', '/');
                    var f = Path.GetFullPath(file);
                    if (f.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    {
                        var rel = Path.GetRelativePath(full, f);
                        var dir = Path.GetDirectoryName(rel) ?? "";
                        var baseName = Path.GetFileName(full);
                        var folder = string.IsNullOrEmpty(dir) ? baseName : baseName + "/" + dir.Replace('\\', '/');
                        return (folder, r);
                    }
                }
                else if (File.Exists(r))
                {
                    if (string.Equals(Path.GetFullPath(r), Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase))
                    {
                        var parent = Path.GetDirectoryName(Path.GetFullPath(file)) ?? "";
                        return (Path.GetFileName(parent), r);
                    }
                }
            }
            var p = Path.GetDirectoryName(Path.GetFullPath(file)) ?? "";
            return (Path.GetFileName(p), p);
        }

        static bool IsSkippedDirName(string name)
            => ScanSkipDirs.Contains(name) || name.StartsWith(".");

        static bool IsInsideDataDir(string path)
        {
            try
            {
                var data = Path.GetFullPath(Paths.DataDir).TrimEnd('\\', '/');
                var p = Path.GetFullPath(path);
                return p.StartsWith(data + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        static bool HasSkippedSegment(string root, string file)
        {
            try
            {
                var rel = Path.GetRelativePath(root, file);
                var parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return parts.Any(IsSkippedDirName);
            }
            catch { return false; }
        }

        public async Task<JsonObject> ImportPathsAsync(List<string> paths, ImportOptions options, IProgress<string> progress = null, CancellationToken ct = default)
        {
            if (paths == null || paths.Count == 0) throw new ArgumentException("没有指定路径");
            var opt = options ?? new ImportOptions();
            if (opt.UseOcr && opt.UseAiVision)
                throw new ArgumentException("「OCR 识别」与「AI 图片识别」互斥，只能开启其中一种");
            await _writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var roots = paths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => Path.GetFullPath(p.Trim().Trim('"'))).ToList();
                var files = new List<string>();
                var imgFiles = new List<string>();
                var audioFiles = new List<string>();
                var otherFiles = new List<string>();
                void Classify(string path)
                {
                    var ext = KbExtractor.NormalizeExt(Path.GetExtension(path));
                    if (KbExtractor.SupportedExt.Contains(ext)) files.Add(path);
                    else if (KbExtractor.ImageExt.Contains(ext)) imgFiles.Add(path);
                    else if (KbExtractor.AudioExt.Contains(ext)) audioFiles.Add(path);
                    else if (opt.IndexOtherFiles) otherFiles.Add(path);
                }
                foreach (var r in roots)
                {
                    if (File.Exists(r))
                    {
                        if (IsInsideDataDir(r) && IsAppStateFile(Path.GetFileName(r))) continue;
                        Classify(r);
                        continue;
                    }
                    if (!Directory.Exists(r)) continue;
                    foreach (var f in Directory.EnumerateFiles(r, "*", SearchOption.AllDirectories))
                    {
                        if (HasSkippedSegment(r, f)) continue;
                        if (IsInsideDataDir(f) && IsAppStateFile(Path.GetFileName(f))) continue;
                        Classify(f);
                    }
                }
                files.Sort(StringComparer.OrdinalIgnoreCase);
                imgFiles.Sort(StringComparer.OrdinalIgnoreCase);
                audioFiles.Sort(StringComparer.OrdinalIgnoreCase);
                otherFiles.Sort(StringComparer.OrdinalIgnoreCase);

                HashSet<string> existing;
                var existingMetaPdf = new Dictionary<string, KbDoc>(StringComparer.OrdinalIgnoreCase);
                var existingDocs = new Dictionary<string, KbDoc>(StringComparer.OrdinalIgnoreCase);
                lock (_gate)
                {
                    existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var d in _docOrder)
                    {
                        if (d.MetaOnly && string.Equals(d.FileType, "pdf", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!existingMetaPdf.ContainsKey(d.Name)) existingMetaPdf[d.Name] = d;
                        }
                        else
                        {
                            existing.Add(d.Name);
                            if (!existingDocs.ContainsKey(d.Name)) existingDocs[d.Name] = d;
                        }
                    }
                }

                var added = new JsonArray();
                var failed = new JsonArray();
                var conflicts = new JsonArray();
                int skipped = 0, idx = 0, replaced = 0;
                int total = files.Count + imgFiles.Count + audioFiles.Count + otherFiles.Count;
                bool hasOcr = CapabilityHub.Instance.HasOcrCategory(OcrCategories.Ocr);
                bool hasAi = CapabilityHub.Instance.HasOcrCategory(OcrCategories.AiVision);
                bool hasAsr = CapabilityHub.Instance.HasAsr;
                bool imgRecog = opt.UseOcr || opt.UseAiVision;
                int metaDone = 0, scannedMetaDone = 0;

                foreach (var f in files)
                {
                    ct.ThrowIfCancellationRequested();
                    idx++;
                    var name = Path.GetFileName(f);
                    existingDocs.TryGetValue(name, out var prevDoc);
                    if (prevDoc == null && existing.Contains(name)) { skipped++; continue; }
                    // 扫描型 PDF 未识别时留下的「仅文件名/格式」条目：开了识别或文件有变化时可重新处理（入库时自动替换旧条目）
                    if (prevDoc == null && existingMetaPdf.TryGetValue(name, out var prevMeta))
                    {
                        long len = 0;
                        try { len = new FileInfo(f).Length; } catch { }
                        if (!imgRecog && len == prevMeta.FileSize) { skipped++; continue; }
                    }
                    try
                    {
                        progress?.Report($"正在处理（{idx}/{total}）：{name}");
                        var (folder, root) = FolderOf(f, roots);
                        var data = await File.ReadAllBytesAsync(f, ct).ConfigureAwait(false);
                        var ext = KbExtractor.NormalizeExt(Path.GetExtension(name));
                        KbDoc replaceOld = null;
                        if (prevDoc != null)
                        {
                            // 同名文档：参数没变直接跳过；参数或文件变了则提示（未确认）或确认后重新处理并替换旧文档
                            if (!IsSigType(prevDoc) || ext != "pdf") { skipped++; continue; }
                            var analysis = await Task.Run(() => KbExtractor.AnalyzePdf(data), ct).ConfigureAwait(false);
                            var plan = BuildPdfSig(data.Length, analysis, opt);
                            var oldSig = ImportSig.TryParse(prevDoc.Sig);
                            var changes = ImportSig.Diff(oldSig, plan);
                            if (changes.Count == 0) { skipped++; continue; }
                            if (!opt.ReplaceOnChange)
                            {
                                skipped++;
                                conflicts.Add(ConflictItem(name, f, string.Join("；", changes), oldSig, plan));
                                continue;
                            }
                            replaceOld = prevDoc;
                        }
                        var pdf = new PdfImportReport();
                        var doc = await IngestDocumentAsync(name, data, folder, root, f, opt, progress, pdf, ct).ConfigureAwait(false);
                        if (replaceOld != null) { lock (_gate) DeleteDocLocked(replaceOld.DocId); replaced++; }
                        existing.Add(name);
                        if (doc.MetaOnly) existingDocs.Remove(name); else existingDocs[name] = doc;
                        var item = new JsonObject { ["name"] = name, ["chunks"] = doc.ChunkCount, ["kind"] = pdf.MetaFallback ? "meta" : "doc" };
                        if (replaceOld != null) item["replaced"] = true;
                        AppendPdfInfo(item, pdf);
                        if (pdf.MetaFallback) { metaDone++; scannedMetaDone++; }
                        added.Add(item);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        failed.Add(new JsonObject { ["name"] = f, ["error"] = ex.GetType().Name + ": " + ex.Message });
                    }
                }

                // 图片：按互斥开关走「OCR 识别」或「AI 图片识别」，两个都关则跳过
                int imagesDone = 0, skippedImages = 0;
                if (!imgRecog)
                {
                    skippedImages = imgFiles.Count;
                }
                else
                {
                    foreach (var img in imgFiles)
                    {
                        ct.ThrowIfCancellationRequested();
                        idx++;
                        var name = Path.GetFileName(img);
                        if (opt.UseOcr && !hasOcr)
                        {
                            failed.Add(new JsonObject { ["name"] = img, ["error"] = "OCR 识别未就绪：请检查「设置 → OCR 识别」的后端配置" });
                            continue;
                        }
                        if (opt.UseAiVision && !hasAi)
                        {
                            failed.Add(new JsonObject { ["name"] = img, ["error"] = "AI 图片识别未就绪：未配置支持图片输入的多模态问答模型" });
                            continue;
                        }
                        try
                        {
                            KbDoc replaceOld = null;
                            if (existingDocs.TryGetValue(name, out var prevImgDoc))
                            {
                                if (!IsSigType(prevImgDoc)) { skipped++; continue; }
                                var ext0 = KbExtractor.NormalizeExt(Path.GetExtension(name));
                                long sz0 = 0;
                                try { sz0 = new FileInfo(img).Length; } catch { }
                                var plan = BuildImageSig(opt, ext0, sz0);
                                var oldSig = ImportSig.TryParse(prevImgDoc.Sig);
                                var changes = ImportSig.Diff(oldSig, plan);
                                if (changes.Count == 0) { skipped++; continue; }
                                if (!opt.ReplaceOnChange)
                                {
                                    skipped++;
                                    conflicts.Add(ConflictItem(name, img, string.Join("；", changes), oldSig, plan));
                                    continue;
                                }
                                replaceOld = prevImgDoc;
                            }
                            progress?.Report($"{(opt.UseOcr ? "OCR 识别" : "AI 图片识别")}（{idx}/{total}）：{name}");
                            var (folder, root) = FolderOf(img, roots);
                            var doc = await IngestImageWithOcrAsync(img, folder, root, opt, ct).ConfigureAwait(false);
                            if (replaceOld != null) { lock (_gate) DeleteDocLocked(replaceOld.DocId); replaced++; }
                            existing.Add(name);
                            existingDocs[name] = doc;
                            imagesDone++;
                            var imgItem = new JsonObject { ["name"] = name, ["chunks"] = doc.ChunkCount, ["kind"] = opt.UseOcr ? "ocr" : "ai" };
                            if (replaceOld != null) imgItem["replaced"] = true;
                            added.Add(imgItem);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            failed.Add(new JsonObject { ["name"] = img, ["error"] = ex.GetType().Name + ": " + ex.Message });
                        }
                    }
                }

                // 音频 / 视频：只有打开 ASR 开关且已注册 ASR 能力才处理
                int audioDone = 0, skippedAudio = 0;
                if (!opt.UseAsr)
                {
                    skippedAudio = audioFiles.Count;
                }
                else
                {
                    foreach (var aud in audioFiles)
                    {
                        ct.ThrowIfCancellationRequested();
                        idx++;
                        var name = Path.GetFileName(aud);
                        if (!hasAsr)
                        {
                            failed.Add(new JsonObject { ["name"] = aud, ["error"] = "未安装 ASR 能力模块，音频未处理" });
                            continue;
                        }
                        try
                        {
                            KbDoc replaceOld = null;
                            if (existingDocs.TryGetValue(name, out var prevAudDoc))
                            {
                                if (!IsSigType(prevAudDoc)) { skipped++; continue; }
                                var ext0 = KbExtractor.NormalizeExt(Path.GetExtension(name));
                                long sz0 = 0;
                                try { sz0 = new FileInfo(aud).Length; } catch { }
                                var plan = BuildAudioSig(ext0, sz0);
                                var oldSig = ImportSig.TryParse(prevAudDoc.Sig);
                                var changes = ImportSig.Diff(oldSig, plan);
                                if (changes.Count == 0) { skipped++; continue; }
                                if (!opt.ReplaceOnChange)
                                {
                                    skipped++;
                                    conflicts.Add(ConflictItem(name, aud, string.Join("；", changes), oldSig, plan));
                                    continue;
                                }
                                replaceOld = prevAudDoc;
                            }
                            progress?.Report($"ASR 转写（{idx}/{total}）：{name}");
                            var (folder, root) = FolderOf(aud, roots);
                            var doc = await IngestAudioWithAsrAsync(aud, folder, root, ct).ConfigureAwait(false);
                            if (replaceOld != null) { lock (_gate) DeleteDocLocked(replaceOld.DocId); replaced++; }
                            existing.Add(name);
                            existingDocs[name] = doc;
                            audioDone++;
                            var audItem = new JsonObject { ["name"] = name, ["chunks"] = doc.ChunkCount, ["kind"] = "asr" };
                            if (replaceOld != null) audItem["replaced"] = true;
                            added.Add(audItem);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            failed.Add(new JsonObject { ["name"] = aud, ["error"] = ex.GetType().Name + ": " + ex.Message });
                        }
                    }
                }

                // 其他不支持的格式：只记录文件名、格式与大小（不解析内容）
                foreach (var o in otherFiles)
                {
                    ct.ThrowIfCancellationRequested();
                    idx++;
                    var name = Path.GetFileName(o);
                    if (existing.Contains(name)) { skipped++; continue; }
                    try
                    {
                        progress?.Report($"记录文件名/格式（{idx}/{total}）：{name}");
                        var (folder, root) = FolderOf(o, roots);
                        var doc = await IngestMetaOnlyAsync(o, folder, root, o, ct).ConfigureAwait(false);
                        existing.Add(name);
                        metaDone++;
                        added.Add(new JsonObject { ["name"] = name, ["chunks"] = doc.ChunkCount, ["kind"] = "meta" });
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        failed.Add(new JsonObject { ["name"] = o, ["error"] = ex.GetType().Name + ": " + ex.Message });
                    }
                }

                return new JsonObject
                {
                    ["found"] = total,
                    ["added"] = added,
                    ["failed"] = failed,
                    ["skipped"] = skipped,
                    ["skipped_images"] = skippedImages,
                    ["skipped_audio"] = skippedAudio,
                    ["images_done"] = imagesDone,
                    ["audio_done"] = audioDone,
                    ["meta_added"] = metaDone,
                    ["scanned_meta"] = scannedMetaDone,
                    ["conflicts"] = conflicts,
                    ["replaced"] = replaced,
                };
            }
            finally
            {
                _writeGate.Release();
            }
        }

        public async Task<JsonObject> ScanDataDirAsync(IProgress<string> progress = null, CancellationToken ct = default)
        {
            await _writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                HashSet<string> existing;
                lock (_gate) existing = _docOrder.Select(d => d.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var added = new JsonArray();
                var failed = new JsonArray();
                var files = CollectFiles(Paths.DataDir);
                foreach (var f in files)
                {
                    ct.ThrowIfCancellationRequested();
                    var name = Path.GetFileName(f);
                    if (existing.Contains(name)) continue;
                    try
                    {
                        progress?.Report("正在处理：" + name);
                        var data = await File.ReadAllBytesAsync(f, ct).ConfigureAwait(false);
                        var doc = await IngestDocumentAsync(name, data, "", "", f, new ImportOptions(), progress, null, ct).ConfigureAwait(false);
                        existing.Add(name);
                        added.Add(name);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        failed.Add(new JsonObject { ["name"] = name, ["error"] = ex.GetType().Name + ": " + ex.Message });
                    }
                }
                return new JsonObject { ["added"] = added, ["failed"] = failed };
            }
            finally
            {
                _writeGate.Release();
            }
        }

        public async Task<JsonObject> UploadAsync(string filePath, ImportOptions options, IProgress<string> progress = null, CancellationToken ct = default)
        {
            var opt = options ?? new ImportOptions();
            if (opt.UseOcr && opt.UseAiVision)
                throw new NotSupportedException("「OCR 识别」与「AI 图片识别」互斥，只能开启其中一种");
            var name = Path.GetFileName(filePath);
            var ext = KbExtractor.NormalizeExt(Path.GetExtension(name));
            bool isImage = KbExtractor.ImageExt.Contains(ext);
            bool isAudio = KbExtractor.AudioExt.Contains(ext);
            bool isDoc = KbExtractor.SupportedExt.Contains(ext);
            bool isOther = !isImage && !isAudio && !isDoc;
            if (isImage)
            {
                if (!opt.UseOcr && !opt.UseAiVision) throw new NotSupportedException("未开启「OCR 识别」或「AI 图片识别」，图片不会入库");
                if (opt.UseOcr && !CapabilityHub.Instance.HasOcrCategory(OcrCategories.Ocr))
                    throw new NotSupportedException("OCR 识别未就绪：请检查「设置 → OCR 识别」的后端配置");
                if (opt.UseAiVision && !CapabilityHub.Instance.HasOcrCategory(OcrCategories.AiVision))
                    throw new NotSupportedException("AI 图片识别未就绪：未配置支持图片输入的多模态问答模型");
            }
            if (isAudio)
            {
                if (!opt.UseAsr) throw new NotSupportedException("未开启 ASR 开关，音频不会入库");
                if (!CapabilityHub.Instance.HasAsr) throw new NotSupportedException("未安装 ASR 能力模块，音频不会入库");
            }

            progress?.Report($"读取 {name} …");
            var bytes = await File.ReadAllBytesAsync(filePath, ct).ConfigureAwait(false);
            await _writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // 扫描型 PDF 未识别时留下的「仅文件名/格式」条目（同名可替换）；其余同名文档只有在识别参数 / 文件变化时才可能替换
                KbDoc prevMeta = null, prevDoc = null;
                lock (_gate)
                {
                    foreach (var d in _docOrder)
                    {
                        if (!string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
                        if (d.MetaOnly && string.Equals(d.FileType, "pdf", StringComparison.OrdinalIgnoreCase)) { prevMeta ??= d; continue; }
                        prevDoc ??= d;
                    }
                }
                KbDoc replaceDoc = null;
                if (prevDoc != null)
                {
                    ImportSig plan = null;
                    if (IsSigType(prevDoc))
                    {
                        if (ext == "pdf") plan = BuildPdfSig(bytes.Length, await Task.Run(() => KbExtractor.AnalyzePdf(bytes), ct).ConfigureAwait(false), opt);
                        else if (isImage) plan = BuildImageSig(opt, ext, bytes.Length);
                        else if (isAudio) plan = BuildAudioSig(ext, bytes.Length);
                    }
                    if (plan == null)
                        return new JsonObject { ["name"] = name, ["chunks"] = 0, ["size"] = bytes.Length, ["skipped"] = true };
                    var oldSig = ImportSig.TryParse(prevDoc.Sig);
                    var changes = ImportSig.Diff(oldSig, plan);
                    if (changes.Count == 0)
                        return new JsonObject { ["name"] = name, ["chunks"] = 0, ["size"] = bytes.Length, ["skipped"] = true };
                    if (!opt.ReplaceOnChange)
                    {
                        var c = new JsonObject
                        {
                            ["name"] = name,
                            ["chunks"] = 0,
                            ["size"] = bytes.Length,
                            ["skipped"] = true,
                            ["conflict"] = true,
                            ["change"] = string.Join("；", changes),
                            ["old"] = oldSig?.Label ?? "",
                            ["new"] = plan.Label,
                        };
                        return c;
                    }
                    replaceDoc = prevDoc;
                }

                // 其他不支持的格式：不复制文件，只记录文件名、格式与大小
                if (isOther)
                {
                    progress?.Report("记录文件名/格式 " + name + " …");
                    var md = await IngestMetaOnlyAsync(filePath, "上传", filePath, filePath, ct).ConfigureAwait(false);
                    return new JsonObject { ["name"] = name, ["chunks"] = md.ChunkCount, ["size"] = bytes.Length, ["kind"] = "meta" };
                }

                Directory.CreateDirectory(UploadsDir);
                var safe = Path.GetFileName(name);
                var dest = Path.Combine(UploadsDir, safe);
                if (prevMeta == null && replaceDoc == null)
                {
                    int n = 1;
                    while (File.Exists(dest))
                    {
                        dest = Path.Combine(UploadsDir, Path.GetFileNameWithoutExtension(safe) + $"({n})" + Path.GetExtension(safe));
                        n++;
                    }
                }
                await File.WriteAllBytesAsync(dest, bytes, ct).ConfigureAwait(false);
                var destName = Path.GetFileName(dest);

                progress?.Report((isImage ? (opt.UseOcr ? "OCR 识别" : "AI 图片识别") : isAudio ? "ASR 转写" : "解析并向量化") + $" {destName}（{bytes.Length / 1024.0:F0} KB）…");
                var pdf = new PdfImportReport();
                KbDoc doc = isImage
                    ? await IngestImageWithOcrAsync(dest, "上传", UploadsDir, opt, ct).ConfigureAwait(false)
                    : isAudio
                        ? await IngestAudioWithAsrAsync(dest, "上传", UploadsDir, ct).ConfigureAwait(false)
                        : await IngestDocumentAsync(destName, bytes, "上传", UploadsDir, dest, opt, progress, pdf, ct).ConfigureAwait(false);
                if (replaceDoc != null) lock (_gate) DeleteDocLocked(replaceDoc.DocId);
                var res = new JsonObject { ["name"] = destName, ["chunks"] = doc.ChunkCount, ["size"] = bytes.Length };
                if (pdf.MetaFallback) res["kind"] = "meta";
                if (replaceDoc != null) res["replaced"] = true;
                AppendPdfInfo(res, pdf);
                return res;
            }
            finally
            {
                _writeGate.Release();
            }
        }

        /// <summary>删除一篇文档及其分块 / 向量并重建内存索引（调用方需持有 _gate / 写锁）。</summary>
        void DeleteDocLocked(string docId)
        {
            if (!_docs.ContainsKey(docId)) return;
            using var tx = _db.BeginTransaction();
            using (var cmd = _db.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM embeddings WHERE chunk_id IN (SELECT id FROM chunks WHERE doc_id=$d)";
                cmd.Parameters.AddWithValue("$d", docId);
                cmd.ExecuteNonQuery();
            }
            using (var cmd = _db.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM chunks WHERE doc_id=$d";
                cmd.Parameters.AddWithValue("$d", docId);
                cmd.ExecuteNonQuery();
            }
            using (var cmd = _db.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM docs WHERE doc_id=$d";
                cmd.Parameters.AddWithValue("$d", docId);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
            var needVectors = _denseReady;
            var oldKey = _indexKey;
            LoadMemoryLocked();
            _indexKey = oldKey;
            if (needVectors && _embedder != null && _embedder.Key == _indexKey)
            {
                if (_chunks.Count == 0) { _vectors = new List<float[]>(); _denseReady = true; }
                else LoadVectorsLocked();
            }
        }

        public async Task<JsonObject> DeleteDocAsync(string docId, CancellationToken ct = default)
        {
            await _writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                lock (_gate) DeleteDocLocked(docId);
                return new JsonObject { ["ok"] = true };
            }
            finally
            {
                _writeGate.Release();
            }
        }

        // ───────────────────────── 索引重建 ─────────────────────────
        public async Task RebuildEmbeddingsAsync(IProgress<(int done, int total)> progress = null, CancellationToken ct = default)
        {
            await _writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ModelProfile ep;
                IEmbeddingProvider provider;
                List<KbChunk> snapshot;
                lock (_gate)
                {
                    ep = _config.Embed.ActiveProfile;
                    if (ep == null || ep.Kind == "none")
                        throw new InvalidOperationException("当前向量模型是「仅 BM25」，不需要建立向量索引");
                    provider = _embedder;
                    snapshot = _chunks.ToList();
                }
                if (provider == null)
                {
                    provider = await Task.Run(() => EmbeddingProviderFactory.Create(ep, Paths.Root), ct).ConfigureAwait(false);
                }
                if (snapshot.Count == 0)
                {
                    lock (_gate)
                    {
                        using var tx0 = _db.BeginTransaction();
                        Exec("DELETE FROM embeddings", tx0);
                        SetMeta("embed_key", provider.Key, tx0);
                        SetMeta("embed_dim", provider.Dim.ToString(), tx0);
                        SetMeta("embed_label", provider.Label, tx0);
                        SetMeta("embed_model", provider.ModelName, tx0);
                        tx0.Commit();
                        _indexKey = provider.Key; _indexDim = provider.Dim; _indexLabel = provider.Label; _indexModel = provider.ModelName;
                        if (!ReferenceEquals(provider, _embedder)) { try { provider.Dispose(); } catch { } }
                        _vectors = new List<float[]>();
                        _denseReady = _embedder != null && _embedder.Key == _indexKey;
                    }
                    progress?.Report((0, 0));
                    return;
                }
                var texts = snapshot.Select(c => c.Text).ToList();
                var vecs = await Task.Run(() => provider.Embed(texts, (d, t) => progress?.Report((d, t))), ct).ConfigureAwait(false);
                int dim = vecs[0].Length;
                if (vecs.Any(v => v == null || v.Length != dim))
                    throw new InvalidOperationException("向量维度不一致，无法写入索引");

                lock (_gate)
                {
                    if (_chunks.Count != snapshot.Count || snapshot.Where((c, i) => _chunks[i].Id != c.Id).Any())
                        throw new InvalidOperationException("重建期间文档发生变化，请重试");
                    using var tx = _db.BeginTransaction();
                    using (var del = _db.CreateCommand()) { del.Transaction = tx; del.CommandText = "DELETE FROM embeddings"; del.ExecuteNonQuery(); }
                    using (var cmd = _db.CreateCommand())
                    {
                        cmd.Transaction = tx;
                        cmd.CommandText = "INSERT INTO embeddings(chunk_id,dim,vec) VALUES($c,$d,$v)";
                        var pC = cmd.Parameters.Add("$c", SqliteType.Integer);
                        var pD = cmd.Parameters.Add("$d", SqliteType.Integer);
                        var pV = cmd.Parameters.Add("$v", SqliteType.Blob);
                        for (int i = 0; i < snapshot.Count; i++)
                        {
                            pC.Value = snapshot[i].Id; pD.Value = dim; pV.Value = ToBytes(vecs[i]);
                            cmd.ExecuteNonQuery();
                        }
                    }
                    SetMeta("embed_key", provider.Key, tx);
                    SetMeta("embed_dim", dim.ToString(), tx);
                    SetMeta("embed_label", provider.Label, tx);
                    SetMeta("embed_model", provider.ModelName, tx);
                    tx.Commit();

                    _indexKey = provider.Key; _indexDim = dim; _indexLabel = provider.Label; _indexModel = provider.ModelName;
                    if (ReferenceEquals(provider, _embedder) || _embedder == null)
                    {
                        if (_embedder == null) _embedder = provider;
                        _vectors = vecs.ToList();
                        _denseReady = _embedder.Key == _indexKey;
                    }
                    else
                    {
                        try { provider.Dispose(); } catch { }
                        _vectors = null;
                        _denseReady = false;
                    }
                }
                progress?.Report((snapshot.Count, snapshot.Count));
            }
            finally
            {
                _writeGate.Release();
            }
        }

        public async Task<int> TestEmbeddingAsync(ModelProfile p, CancellationToken ct = default)
        {
            if (p == null || p.Kind == "none") return 0;
            var dim = await Task.Run(() =>
            {
                using var provider = EmbeddingProviderFactory.Create(p, Paths.Root);
                var v = provider.Embed(new[] { "这是一条测试文本" });
                return v[0].Length;
            }, ct).ConfigureAwait(false);
            return dim;
        }

        // ───────────────────────── 自动监控 ─────────────────────────
        public WatchDto GetWatch()
        {
            lock (_gate)
            {
                return new WatchDto
                {
                    Enabled = _watchEnabled,
                    Interval = _watchInterval,
                    LastScan = _watchLastScan,
                    Events = _watchEvents.ToList(),
                };
            }
        }

        public WatchDto SetWatch(bool enabled)
        {
            bool startTask = false;
            lock (_gate)
            {
                if (_watchEnabled != enabled)
                {
                    _watchEnabled = enabled;
                    PushEvent("info", enabled ? "已开启自动监控" : "已关闭自动监控");
                }
                if (enabled && (_watchTask == null || _watchTask.IsCompleted))
                {
                    startTask = true;
                }
            }
            if (startTask)
                _watchTask = Task.Run(WatchLoopAsync);
            return GetWatch();
        }

        void PushEvent(string kind, string text)
        {
            _watchEvents.Insert(0, new WatchEventDto { T = DateTime.Now.ToString("HH:mm:ss"), Kind = kind, Text = text });
            if (_watchEvents.Count > 40) _watchEvents.RemoveRange(40, _watchEvents.Count - 40);
        }

        async Task WatchLoopAsync()
        {
            while (true)
            {
                lock (_gate) { if (!_watchEnabled) break; }
                try
                {
                    await Task.Delay(_watchInterval * 1000).ConfigureAwait(false);
                    bool still;
                    lock (_gate) still = _watchEnabled;
                    if (!still) break;
                    await ScanForWatchAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    lock (_gate) PushEvent("err", "扫描出错：" + ex.Message);
                }
            }
        }

        async Task ScanForWatchAsync()
        {
            await _writeGate.WaitAsync().ConfigureAwait(false);
            try
            {
                HashSet<string> existing;
                lock (_gate) existing = _docOrder.Select(d => d.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var f in CollectFiles(Paths.DataDir))
                {
                    var name = Path.GetFileName(f);
                    if (existing.Contains(name)) continue;
                    try
                    {
                        var data = await File.ReadAllBytesAsync(f).ConfigureAwait(false);
                        var doc = await IngestDocumentAsync(name, data, "", "", f, new ImportOptions(), null, null, default).ConfigureAwait(false);
                        existing.Add(name);
                        lock (_gate) PushEvent("ok", $"{name} → {doc.ChunkCount} 块");
                    }
                    catch (Exception ex)
                    {
                        lock (_gate) PushEvent("err", $"{name} 失败：{ex.Message}");
                    }
                }
                lock (_gate)
                {
                    _watchLastScan = DateTime.Now.ToString("HH:mm:ss");
                }
            }
            finally
            {
                _writeGate.Release();
            }
        }

        // ───────────────────────── 模型发现 ─────────────────────────
        public DiscoveredModels DiscoverModels(string ollamaBase = "http://127.0.0.1:11434")
        {
            var res = new DiscoveredModels { OllamaBase = ollamaBase };
            // 本机 Ollama（只探测，不启动）
            try
            {
                using var http = new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(1.8) };
                using var resp = http.GetAsync(ollamaBase.TrimEnd('/') + "/api/tags").GetAwaiter().GetResult();
                if (resp.IsSuccessStatusCode)
                {
                    var txt = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    var arr = JsonNode.Parse(txt)?["models"] as JsonArray;
                    if (arr != null)
                    {
                        res.OllamaOnline = true;
                        foreach (var m in arr)
                        {
                            var n = m?["name"]?.GetValue<string>();
                            if (!string.IsNullOrWhiteSpace(n) && !res.OllamaModels.Contains(n)) res.OllamaModels.Add(n);
                        }
                    }
                }
            }
            catch { }

            // 用户自备 ONNX 模型目录：models\<名字>\meta.json + model.onnx + vocab.txt
            try
            {
                if (Directory.Exists(ModelsDir))
                {
                    foreach (var dir in Directory.GetDirectories(ModelsDir))
                    {
                        var meta = Path.Combine(dir, "meta.json");
                        if (!File.Exists(meta)) continue;
                        try
                        {
                            var o = JsonNode.Parse(File.ReadAllText(meta, Encoding.UTF8))?.AsObject();
                            bool hasTok = File.Exists(Path.Combine(dir, "tokenizer.json"));
                            var info = new ExternalModelInfo
                            {
                                Name = Path.GetFileName(dir),
                                Dir = dir,
                                Label = o?["label"]?.GetValue<string>() ?? Path.GetFileName(dir),
                                Dim = o?["dim"]?.GetValue<int>() ?? 0,
                                Pooling = o?["pooling"]?.GetValue<string>() ?? (hasTok ? "last" : "cls"),
                                Tokenizer = hasTok ? "qwen" : "bert",
                                QueryPrefix = o?["query_prefix"]?.GetValue<string>() ?? "",
                            };
                            res.External.Add(info);
                        }
                        catch { }
                    }
                }
            }
            catch { }
            return res;
        }

        public void Dispose()
        {
            try
            {
                lock (_gate) { _watchEnabled = false; }
                try { _embedder?.Dispose(); } catch { }
                try { _db?.Dispose(); } catch { }
            }
            catch { }
        }
    }
}
