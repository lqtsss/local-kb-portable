using System.Collections.Generic;
using System.Text.Json;

// 模块清单（modules\<id>\module.json）与 sidecar 通信协议契约。
// 模块分三类载体：
//   builtin  编进主 exe，零依赖（现有 bge / Qwen / BM25 / 文本抽取器）
//   sidecar  独立进程，stdin/stdout 按 NDJSON 收发 JSON-RPC（OCR / ASR / 重排）
//   remote   本机或云端 HTTP 接口（Ollama / OpenAI 兼容，直接复用现有通道）
namespace Workbench.Contracts
{
    public static class ModuleKinds
    {
        public const string Builtin = "builtin";
        public const string Sidecar = "sidecar";
        public const string Remote = "remote";
    }

    /// <summary>能力类型常量，与 CapabilityContracts 的接口一一对应。</summary>
    public static class CapabilityTypes
    {
        public const string Extractor = "extractor";
        public const string Ocr = "ocr";
        public const string Asr = "asr";
        public const string Embedding = "embedding";
        public const string Chat = "chat";
        public const string Rerank = "rerank";
    }

    /// <summary>模块声明自己提供的能力（写入 module.json 的 capabilities 数组）。</summary>
    public sealed class CapabilityDecl
    {
        /// <summary>CapabilityTypes 之一。</summary>
        public string Type { get; set; } = "";
        public string Id { get; set; } = "";
        public string DisplayName { get; set; } = "";
        /// <summary>适用扩展名（抽取器 / OCR / 转写器需要）。</summary>
        public List<string> Extensions { get; set; } = new();
    }

    /// <summary>模块设置项声明：设置页按此自动生成表单，模块不注入 WPF 控件。</summary>
    public sealed class SettingDecl
    {
        public string Key { get; set; } = "";
        public string Label { get; set; } = "";
        /// <summary>string | password | number | bool | enum | path</summary>
        public string Type { get; set; } = "string";
        public string Default { get; set; }
        public string Description { get; set; }
        /// <summary>Type == "enum" 时的可选值。</summary>
        public List<string> Options { get; set; }
        public bool Required { get; set; }
    }

    /// <summary>sidecar 进程启动描述。</summary>
    public sealed class SidecarDecl
    {
        /// <summary>相对于模块目录的可执行文件路径（或 PATH 中的命令）。</summary>
        public string Command { get; set; } = "";
        public List<string> Args { get; set; } = new();
        public int StartupTimeoutMs { get; set; } = 15000;
        /// <summary>单次请求超时；0 表示不设上限（长音频/长 PDF 由模块自己报进度）。</summary>
        public int RequestTimeoutMs { get; set; }
        public Dictionary<string, string> Env { get; set; }
    }

    /// <summary>模型 / 资源按需下载描述：下载前必须向用户展示体积与许可。</summary>
    public sealed class DownloadDecl
    {
        public string Url { get; set; } = "";
        public long SizeBytes { get; set; }
        public string Sha256 { get; set; } = "";
        public string Destination { get; set; } = "";
    }

    /// <summary>modules\&lt;id&gt;\module.json 的反序列化目标。</summary>
    public sealed class ModuleManifest
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Version { get; set; } = "";
        public string Description { get; set; } = "";
        public string License { get; set; } = "";
        /// <summary>宿主契约版本；与 ContractVersion.Current 不符时宿主应拒绝加载并提示。</summary>
        public int ContractVersion { get; set; } = 1;
        /// <summary>ModuleKinds 之一。</summary>
        public string Kind { get; set; } = ModuleKinds.Sidecar;
        public List<CapabilityDecl> Capabilities { get; set; } = new();
        public SidecarDecl Sidecar { get; set; }
        public List<SettingDecl> Settings { get; set; } = new();
        public DownloadDecl Download { get; set; }
    }

    /// <summary>
    /// sidecar 线路协议：stdin/stdout 每行一个 JSON（UTF-8，NDJSON）。
    /// 请求：{"id":"1","method":"extract","params":{...}}（params 即 ExtractRequest / OcrRequest / TranscribeRequest 的 JSON 形式）
    /// 响应：{"id":"1","ok":true,"result":{...}}（result 即 ExtractResult / OcrResult / TranscribeResult）
    /// 事件：{"id":"1","type":"progress","fraction":0.5,"stage":"page 3/10"} 或 {"id":"1","type":"partial","segment":{...}}
    /// 错误：{"id":"1","ok":false,"error":{"code":"...","message":"..."}}
    /// </summary>
    public static class SidecarProtocol
    {
        public const string Version = "wb-capability/1";
        public const string MethodCapabilities = "capabilities";
        public const string MethodExtract = "extract";
        public const string MethodOcr = "ocr";
        public const string MethodTranscribe = "transcribe";
        public const string MethodCancel = "cancel";
        public const string MethodShutdown = "shutdown";
        public const string EventProgress = "progress";
        public const string EventPartial = "partial";
    }

    public sealed class RpcRequest
    {
        public string Id { get; set; } = "";
        public string Method { get; set; } = "";
        public JsonElement? Params { get; set; }
    }

    public sealed class RpcError
    {
        public string Code { get; set; } = "";
        public string Message { get; set; } = "";
    }

    public sealed class RpcResponse
    {
        public string Id { get; set; } = "";
        public bool Ok { get; set; }
        public JsonElement? Result { get; set; }
        public RpcError Error { get; set; }
    }

    public sealed class RpcEvent
    {
        public string Id { get; set; } = "";
        /// <summary>SidecarProtocol.EventProgress 或 EventPartial。</summary>
        public string Type { get; set; } = "";
        public double Fraction { get; set; }
        public string Stage { get; set; }
        public TranscriptSegment Segment { get; set; }
    }
}
