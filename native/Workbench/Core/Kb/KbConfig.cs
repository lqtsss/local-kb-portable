using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Workbench
{
    /// <summary>一套模型配置（向量或问答）：内置 ONNX / 外部 ONNX 目录 / 本机 Ollama / OpenAI 兼容接口 / 不生成。</summary>
    public class ModelProfile
    {
        public string Id { get; set; } = "";
        public string Label { get; set; } = "";
        /// <summary>builtin | onnx | ollama | openai | none</summary>
        public string Kind { get; set; } = "";
        public string Base { get; set; } = "";
        public string Key { get; set; } = "";
        public string Model { get; set; } = "";
        public string Dir { get; set; } = "";
        public int Dim { get; set; }
        public string Pooling { get; set; } = "cls";
        /// <summary>检索查询侧的前缀指令（如 Qwen3-Embedding 的 "Instruct: …\nQuery: "），仅用于查询向量。</summary>
        public string QueryPrefix { get; set; } = "";

        [JsonIgnore]
        public bool NeedsBase => Kind == "ollama" || Kind == "openai";
        [JsonIgnore]
        public bool NeedsKey => Kind == "openai";
        [JsonIgnore]
        public bool NeedsModel => Kind == "ollama" || Kind == "openai";
    }

    public class ModelProfileGroup
    {
        public string Active { get; set; } = "";
        public List<ModelProfile> Profiles { get; set; } = new();

        [JsonIgnore]
        public ModelProfile ActiveProfile
        {
            get
            {
                var p = Profiles.FirstOrDefault(x => x.Id == Active);
                return p ?? Profiles.FirstOrDefault();
            }
        }
    }

    /// <summary>OCR 识别（专用 OCR）后端配置：本地轻量 Windows OCR 或高精度 OpenAI 兼容 OCR 接口。</summary>
    public class OcrConfig
    {
        /// <summary>local（本地 Windows OCR）| api（高精度 OCR 接口）</summary>
        public string Mode { get; set; } = "local";
        public string Base { get; set; } = "";
        public string Key { get; set; } = "";
        public string Model { get; set; } = "";

        [JsonIgnore]
        public bool UsesApi => string.Equals(Mode, "api", StringComparison.OrdinalIgnoreCase);
        [JsonIgnore]
        public bool ApiReady => !string.IsNullOrWhiteSpace(Base) && !string.IsNullOrWhiteSpace(Model);

        public OcrConfig Clone() => new() { Mode = Mode, Base = Base, Key = Key, Model = Model };
    }

    public class KbModelConfig
    {
        public ModelProfileGroup Embed { get; set; } = new();
        public ModelProfileGroup Chat { get; set; } = new();
        public OcrConfig Ocr { get; set; } = new();
    }

    /// <summary>data\models.json 的读写与默认值。</summary>
    public static class ModelConfigStore
    {
        public const string BuiltinEmbedId = "builtin:bge-small-zh-v1.5";
        public const string NoneChatId = "none";

        static readonly JsonSerializerOptions JsonOpts = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        public static string FilePath => Path.Combine(Paths.DataDir, "models.json");

        public static KbModelConfig Load()
        {
            KbModelConfig cfg = null;
            try
            {
                if (File.Exists(FilePath))
                    cfg = JsonSerializer.Deserialize<KbModelConfig>(File.ReadAllText(FilePath, Encoding.UTF8), JsonOpts);
            }
            catch { cfg = null; }
            if (cfg == null) cfg = new KbModelConfig();
            bool changed = ApplyDefaults(cfg);
            if (changed || !File.Exists(FilePath))
            {
                try { Save(cfg); } catch { }
            }
            return cfg;
        }

        public static bool ApplyDefaults(KbModelConfig cfg)
        {
            bool changed = false;
            cfg.Embed ??= new ModelProfileGroup();
            cfg.Chat ??= new ModelProfileGroup();
            if (cfg.Ocr == null) { cfg.Ocr = new OcrConfig(); changed = true; }
            if (string.IsNullOrWhiteSpace(cfg.Ocr.Mode)) { cfg.Ocr.Mode = "local"; changed = true; }
            cfg.Embed.Profiles ??= new List<ModelProfile>();
            cfg.Chat.Profiles ??= new List<ModelProfile>();

            if (!cfg.Embed.Profiles.Any(p => p.Kind == "builtin"))
            {
                cfg.Embed.Profiles.Insert(0, new ModelProfile
                {
                    Id = BuiltinEmbedId,
                    Label = "内置 · bge-small-zh-v1.5（ONNX，512 维）",
                    Kind = "builtin",
                    Model = "bge-small-zh-v1.5",
                    Dim = 512,
                    Pooling = "cls",
                });
                changed = true;
            }
            if (!cfg.Chat.Profiles.Any(p => p.Kind == "none"))
            {
                cfg.Chat.Profiles.Insert(0, new ModelProfile
                {
                    Id = NoneChatId,
                    Label = "不生成 · 只返回检索片段",
                    Kind = "none",
                });
                changed = true;
            }
            if (string.IsNullOrEmpty(cfg.Embed.Active) || !cfg.Embed.Profiles.Any(p => p.Id == cfg.Embed.Active))
            {
                cfg.Embed.Active = BuiltinEmbedId;
                changed = true;
            }
            if (string.IsNullOrEmpty(cfg.Chat.Active) || !cfg.Chat.Profiles.Any(p => p.Id == cfg.Chat.Active))
            {
                cfg.Chat.Active = NoneChatId;
                changed = true;
            }
            return changed;
        }

        public static void Save(KbModelConfig cfg)
        {
            Directory.CreateDirectory(Paths.DataDir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(cfg, JsonOpts), new UTF8Encoding(false));
        }

        public static string NewId(string kind) => kind + ":" + Guid.NewGuid().ToString("N").Substring(0, 8);
    }
}
