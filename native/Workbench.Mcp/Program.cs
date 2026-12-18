// workbench-mcp —— 本地 AI 工作台的本机 MCP（stdio）适配器。
//
// 薄转发：stdio 上的 MCP JSON-RPC ←→ 工作台 GUI 的回环 HTTP（127.0.0.1:<port> + Bearer token）。
// 不加载模型、不直接读写 SQLite / todos.json；模型与数据始终只由常驻的工作台 GUI 进程持有。
// 端口与 token 每次从 <root>\data\api.json 读取（GUI 重启后无需重启本进程）。
//
// 用法：workbench-mcp.exe --root D:\workbench
//       workbench-mcp.exe --check        （诊断：打印工作台接口健康状态）

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Workbench.Mcp
{
    sealed class ToolException : Exception
    {
        public ToolException(string message) : base(message) { }
    }

    static class Program
    {
        const string ServerName = "workbench";
        const string ServerVersion = "1.0.0";
        const string DefaultProtocol = "2024-11-05";

        static readonly JsonSerializerOptions JsonOpts = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        static readonly JsonSerializerOptions JsonPretty = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, WriteIndented = true };

        static async Task<int> Main(string[] args)
        {
            string rootArg = null;
            bool check = false;
            for (int i = 0; i < args.Length; i++)
            {
                var a = args[i];
                if (a == "--root" && i + 1 < args.Length) rootArg = args[++i];
                else if (a.StartsWith("--root=", StringComparison.Ordinal)) rootArg = a.Substring(7);
                else if (a == "--check") check = true;
                else if (a == "--version") { Console.WriteLine("workbench-mcp " + ServerVersion); return 0; }
            }

            var root = ResolveRoot(rootArg);

            if (check)
            {
                Console.OutputEncoding = new UTF8Encoding(false);
                var api = new ApiClient(root);
                try
                {
                    var h = await api.CallAsync("GET", "/api/health", null, 15, CancellationToken.None).ConfigureAwait(false);
                    Console.WriteLine("root = " + root);
                    Console.WriteLine("health = " + (h?.ToJsonString(JsonPretty) ?? "null"));
                    return 0;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("root = " + root);
                    Console.Error.WriteLine("ERROR: " + ex.Message);
                    return 1;
                }
            }

            // MCP stdio 固定 UTF-8；必须显式指定，避免 Windows 默认 GBK 把中文截坏
            var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false), false);
            var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            var stderr = new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };

            var client = new ApiClient(root);
            Log(stderr, $"started pid={Environment.ProcessId} root={root}");

            string line;
            while ((line = await stdin.ReadLineAsync().ConfigureAwait(false)) != null)
            {
                line = line.Trim('\uFEFF', ' ', '\t', '\r', '\n');
                if (line.Length == 0) continue;

                JsonNode parsed;
                try { parsed = JsonNode.Parse(line); }
                catch
                {
                    WriteError(stdout, null, -32700, "Parse error");
                    continue;
                }
                if (parsed is not JsonObject req)
                {
                    WriteError(stdout, null, -32600, "Invalid Request");
                    continue;
                }

                var method = req["method"] is JsonValue mv ? mv.ToString() : "";
                JsonNode id = req.ContainsKey("id") ? req["id"] : null;
                bool isNotification = id == null;
                var prms = req["params"] as JsonObject ?? new JsonObject();

                try
                {
                    switch (method)
                    {
                        case "initialize":
                        {
                            if (isNotification) break;
                            var proto = prms["protocolVersion"] is JsonValue pv && pv.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s)
                                ? s : DefaultProtocol;
                            var result = new JsonObject
                            {
                                ["protocolVersion"] = proto,
                                ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                                ["serverInfo"] = new JsonObject { ["name"] = ServerName, ["version"] = ServerVersion },
                                ["instructions"] = "本地 AI 工作台（D:\\workbench）：知识库检索/问答/导入 与 待办日程读写。"
                                    + "kb_search/kb_ask 需先在界面导入资料；kb_ask 与 kb_import 可能较慢。"
                                    + "todo_apply 与 data\\inbox.json 同一套 op（add/done/update/del）；改任务优先用 id，match 为标题模糊匹配。"
                                    + "工作台 GUI 未运行时工具会返回明确的错误提示。",
                            };
                            WriteResult(stdout, id, result);
                            break;
                        }

                        case "notifications/initialized":
                        case "notifications/cancelled":
                            break;

                        case "ping":
                            if (!isNotification) WriteResult(stdout, id, new JsonObject());
                            break;

                        case "tools/list":
                            if (!isNotification)
                            {
                                var list = JsonNode.Parse(ToolsJson) as JsonArray ?? new JsonArray();
                                WriteResult(stdout, id, new JsonObject { ["tools"] = list });
                            }
                            break;

                        case "tools/call":
                        {
                            if (isNotification) break;
                            var name = prms["name"] is JsonValue nv ? nv.ToString() : "";
                            var targs = prms["arguments"] as JsonObject ?? new JsonObject();
                            if (!KnownTool(name))
                            {
                                WriteError(stdout, id, -32602, "Unknown tool: " + name);
                                break;
                            }
                            JsonObject envelope;
                            try
                            {
                                envelope = await InvokeToolAsync(client, root, name, targs, CancellationToken.None).ConfigureAwait(false);
                            }
                            catch (ToolException ex)
                            {
                                envelope = ToolText(ex.Message, true);
                            }
                            catch (Exception ex)
                            {
                                envelope = ToolText("工具执行失败：" + ex.Message, true);
                            }
                            WriteResult(stdout, id, envelope);
                            break;
                        }

                        default:
                            if (!isNotification) WriteError(stdout, id, -32601, "Method not found: " + method);
                            break;
                    }
                }
                catch (Exception ex)
                {
                    Log(stderr, "handler error: " + ex.Message);
                    if (!isNotification) WriteError(stdout, id, -32603, "Internal error: " + ex.Message);
                }
            }
            return 0;
        }

        static void Log(TextWriter stderr, string msg)
        {
            try { stderr.WriteLine("[workbench-mcp] " + msg); } catch { }
        }

        static void WriteResult(TextWriter stdout, JsonNode id, JsonNode result)
        {
            var msg = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["result"] = result };
            stdout.WriteLine(msg.ToJsonString(JsonOpts));
        }

        static void WriteError(TextWriter stdout, JsonNode id, int code, string message)
        {
            var msg = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id?.DeepClone(),
                ["error"] = new JsonObject { ["code"] = code, ["message"] = message ?? "" },
            };
            stdout.WriteLine(msg.ToJsonString(JsonOpts));
        }

        static string ResolveRoot(string explicitRoot)
        {
            if (!string.IsNullOrWhiteSpace(explicitRoot)) return Path.GetFullPath(explicitRoot.Trim().TrimEnd('\\', '/'));
            var env = Environment.GetEnvironmentVariable("WB_ROOT");
            if (!string.IsNullOrWhiteSpace(env)) return Path.GetFullPath(env.Trim().TrimEnd('\\', '/'));
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            for (var d = dir; d != null; d = d.Parent)
            {
                var data = Path.Combine(d.FullName, "data");
                if (File.Exists(Path.Combine(data, "kb.sqlite")) || File.Exists(Path.Combine(data, "api.json")) || File.Exists(Path.Combine(data, "models.json")))
                    return d.FullName;
            }
            return dir.Parent?.FullName ?? dir.FullName;
        }

        static bool KnownTool(string name) => name is "kb_search" or "kb_ask" or "kb_import" or "kb_status" or "kb_docs" or "todo_list" or "todo_apply";

        // ───────────────────────── 工具实现 ─────────────────────────

        static async Task<JsonObject> InvokeToolAsync(ApiClient api, string root, string name, JsonObject a, CancellationToken ct)
        {
            switch (name)
            {
                case "kb_search":
                    return await KbSearchAsync(api, a, ct).ConfigureAwait(false);
                case "kb_ask":
                    return await KbAskAsync(api, a, ct).ConfigureAwait(false);
                case "kb_import":
                    return await KbImportAsync(api, root, a, ct).ConfigureAwait(false);
                case "kb_status":
                    return await KbStatusAsync(api, ct).ConfigureAwait(false);
                case "kb_docs":
                    return await KbDocsAsync(api, a, ct).ConfigureAwait(false);
                case "todo_list":
                    return await TodoListAsync(api, ct).ConfigureAwait(false);
                case "todo_apply":
                    return await TodoApplyAsync(api, a, ct).ConfigureAwait(false);
            }
            throw new ToolException("未知工具：" + name);
        }

        static JsonObject ToolText(string text, bool isError = false)
        {
            return new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text ?? "" }),
                ["isError"] = isError,
            };
        }

        static async Task<JsonObject> KbSearchAsync(ApiClient api, JsonObject a, CancellationToken ct)
        {
            var q = AStr(a, "q").Trim();
            if (q.Length == 0) return ToolText("参数错误：q 不能为空", true);
            int top = AInt(a, "top", 5, 1, 20);
            var folder = AStr(a, "folder").Trim();

            var url = "/api/search?q=" + Uri.EscapeDataString(q) + "&top=" + top;
            if (folder.Length > 0) url += "&folder=" + Uri.EscapeDataString(folder);
            var res = await api.CallAsync("GET", url, null, 180, ct).ConfigureAwait(false);
            var ro = res as JsonObject ?? new JsonObject();

            var hitsOut = new JsonArray();
            int n = 0;
            if (ro["hits"] is JsonArray hits)
            {
                foreach (var h in hits)
                {
                    if (h is not JsonObject ho) continue;
                    n++;
                    hitsOut.Add(new JsonObject
                    {
                        ["n"] = n,
                        ["doc"] = AStr(ho, "doc"),
                        ["chunk"] = ho["chunk"]?.DeepClone(),
                        ["score"] = ho["score"]?.DeepClone(),
                        ["folder"] = AStr(ho, "folder"),
                        ["image"] = AStr(ho, "image"),
                        ["content"] = Clip(AStr(ho, "content"), 1200),
                    });
                }
            }
            var outObj = new JsonObject
            {
                ["ok"] = true,
                ["query"] = q,
                ["count"] = n,
                ["hits"] = hitsOut,
            };
            if (n == 0) outObj["note"] = "没有命中。可换个说法重试，或用 kb_docs / kb_status 确认资料是否已导入、索引是否匹配。";
            return ToolText(outObj.ToJsonString(JsonPretty));
        }

        static async Task<JsonObject> KbAskAsync(ApiClient api, JsonObject a, CancellationToken ct)
        {
            var q = AStr(a, "q").Trim();
            if (q.Length == 0) return ToolText("参数错误：q 不能为空", true);
            int top = AInt(a, "top", 5, 1, 20);
            var folder = AStr(a, "folder").Trim();

            var body = new JsonObject { ["q"] = q, ["top"] = top };
            if (folder.Length > 0) body["folder"] = folder;
            var res = await api.CallAsync("POST", "/api/ask", body, 600, ct).ConfigureAwait(false);
            var ro = res as JsonObject ?? new JsonObject();

            var cites = new JsonArray();
            int n = 0;
            if (ro["hits"] is JsonArray hits)
            {
                foreach (var h in hits)
                {
                    if (h is not JsonObject ho) continue;
                    n++;
                    cites.Add(new JsonObject
                    {
                        ["n"] = n,
                        ["doc"] = AStr(ho, "doc"),
                        ["chunk"] = ho["chunk"]?.DeepClone(),
                        ["score"] = ho["score"]?.DeepClone(),
                        ["folder"] = AStr(ho, "folder"),
                        ["content"] = Clip(AStr(ho, "content"), 500),
                    });
                }
            }
            var outObj = new JsonObject
            {
                ["ok"] = true,
                ["answer"] = AStr(ro, "answer"),
                ["citations"] = cites,
            };
            return ToolText(outObj.ToJsonString(JsonPretty));
        }

        static async Task<JsonObject> KbImportAsync(ApiClient api, string root, JsonObject a, CancellationToken ct)
        {
            var paths = new List<string>();
            if (a["paths"] is JsonArray pa)
            {
                foreach (var n in pa)
                {
                    if (n == null) continue;
                    var s = n.ToString().Trim();
                    if (s.Length == 0) continue;
                    paths.Add(NormalizePath(root, s));
                }
            }
            var single = AStr(a, "path").Trim();
            if (single.Length > 0) paths.Add(NormalizePath(root, single));
            if (paths.Count == 0) return ToolText("参数错误：paths 不能为空（要导入的文件或文件夹绝对路径）", true);

            var body = new JsonObject
            {
                ["paths"] = new JsonArray(paths.ConvertAll(p => (JsonNode)p).ToArray()),
                ["ocr"] = ABool(a, "ocr"),
                ["vision"] = ABool(a, "vision"),
                ["asr"] = ABool(a, "asr"),
                ["pages"] = AStr(a, "pages"),
                ["replace"] = ABool(a, "replace"),
            };
            var res = await api.CallAsync("POST", "/api/import", body, 1800, ct).ConfigureAwait(false);
            var outObj = res as JsonObject ?? new JsonObject();
            outObj["ok"] = true;
            return ToolText(outObj.ToJsonString(JsonPretty));
        }

        static string NormalizePath(string root, string p)
        {
            try
            {
                if (Path.IsPathRooted(p)) return Path.GetFullPath(p);
                return Path.GetFullPath(Path.Combine(root, p));
            }
            catch { return p; }
        }

        static async Task<JsonObject> KbStatusAsync(ApiClient api, CancellationToken ct)
        {
            var res = await api.CallAsync("GET", "/api/status", null, 180, ct).ConfigureAwait(false);
            var ro = res as JsonObject ?? new JsonObject();

            var outObj = new JsonObject { ["ok"] = true };
            outObj["kb"] = ro["kb"]?.DeepClone();
            outObj["stats"] = ro["stats"]?.DeepClone();
            outObj["embed_dim"] = ro["embed_dim"]?.DeepClone();
            outObj["index_matched"] = ro["index_matched"]?.DeepClone();
            outObj["index_note"] = ro["index_note"]?.DeepClone();
            outObj["data_dir"] = ro["data_dir"]?.DeepClone();

            var providers = new JsonArray();
            if (ro["providers"] is JsonArray ps)
            {
                foreach (var p in ps)
                {
                    if (p is not JsonObject po) continue;
                    providers.Add(new JsonObject
                    {
                        ["label"] = AStr(po, "label"),
                        ["kind"] = AStr(po, "kind"),
                        ["model"] = AStr(po, "model"),
                        ["ready"] = BoolOf(po, "ready"),
                        ["in_use"] = BoolOf(po, "in_use"),
                    });
                    if (BoolOf(po, "in_use") && AStr(po, "kind") == "embedding")
                        outObj["embed"] = new JsonObject
                        {
                            ["label"] = AStr(po, "label"),
                            ["model"] = AStr(po, "model"),
                            ["ready"] = BoolOf(po, "ready"),
                        };
                    if (BoolOf(po, "in_use") && AStr(po, "kind") == "chat")
                        outObj["chat"] = new JsonObject
                        {
                            ["label"] = AStr(po, "label"),
                            ["model"] = AStr(po, "model"),
                            ["ready"] = BoolOf(po, "ready"),
                        };
                }
            }
            outObj["providers"] = providers;
            return ToolText(outObj.ToJsonString(JsonPretty));
        }

        static async Task<JsonObject> KbDocsAsync(ApiClient api, JsonObject a, CancellationToken ct)
        {
            var res = await api.CallAsync("GET", "/api/docs", null, 120, ct).ConfigureAwait(false);
            var ro = res as JsonObject ?? new JsonObject();
            int limit = AInt(a, "limit", 100, 1, 500);
            var folder = AStr(a, "folder").Trim();

            var itemsOut = new JsonArray();
            int total = 0, matched = 0, returned = 0;
            if (ro["items"] is JsonArray items)
            {
                foreach (var it in items)
                {
                    if (it is not JsonObject dto) continue;
                    total++;
                    var f = AStr(dto, "folder");
                    if (folder.Length > 0 && !string.Equals(f, folder, StringComparison.OrdinalIgnoreCase)) continue;
                    matched++;
                    if (returned >= limit) continue;
                    returned++;
                    itemsOut.Add(new JsonObject
                    {
                        ["name"] = AStr(dto, "name"),
                        ["type"] = AStr(dto, "type"),
                        ["size"] = AStr(dto, "size"),
                        ["chunks"] = dto["chunks"]?.DeepClone(),
                        ["folder"] = f,
                        ["tags"] = dto["tags"]?.DeepClone(),
                        ["missing"] = BoolOf(dto, "missing"),
                        ["doc_id"] = AStr(dto, "doc_id"),
                    });
                }
            }
            var outObj = new JsonObject
            {
                ["ok"] = true,
                ["total"] = total,
                ["matched"] = matched,
                ["returned"] = returned,
                ["items"] = itemsOut,
            };
            if (ro["pending"] is JsonArray pending && pending.Count > 0) outObj["pending"] = pending.DeepClone();
            if (matched > returned) outObj["note"] = $"只列出前 {returned}/{matched} 条；可用 folder 过滤或调大 limit。";
            return ToolText(outObj.ToJsonString(JsonPretty));
        }

        static async Task<JsonObject> TodoListAsync(ApiClient api, CancellationToken ct)
        {
            var res = await api.CallAsync("GET", "/api/todos", null, 30, ct).ConfigureAwait(false);
            var ro = res as JsonObject ?? new JsonObject();
            var outObj = new JsonObject
            {
                ["ok"] = true,
                ["count"] = ro["count"]?.DeepClone() ?? 0,
                ["trash_count"] = ro["trash_count"]?.DeepClone() ?? 0,
                ["tasks"] = ro["tasks"]?.DeepClone() ?? new JsonArray(),
            };
            return ToolText(outObj.ToJsonString(JsonPretty));
        }

        static async Task<JsonObject> TodoApplyAsync(ApiClient api, JsonObject a, CancellationToken ct)
        {
            if (a["ops"] is not JsonArray ops || ops.Count == 0)
                return ToolText("参数错误：ops 必须是非空数组（每项含 op：add/done/update/del）", true);
            if (ops.Count > 200) return ToolText("参数错误：单次最多 200 条操作", true);
            foreach (var n in ops)
            {
                if (n is not JsonObject o)
                    return ToolText("参数错误：ops 的每一项都必须是对象", true);
                var kind = AStr(o, "op");
                if (kind is not ("add" or "done" or "update" or "del"))
                    return ToolText("参数错误：不认识的 op「" + kind + "」，支持 add / done / update / del", true);
            }

            var body = new JsonObject { ["ops"] = ops.DeepClone() };
            var res = await api.CallAsync("POST", "/api/todos", body, 30, ct).ConfigureAwait(false);
            var ro = res as JsonObject ?? new JsonObject();
            int ok = IntOf(ro, "ok");
            int fail = IntOf(ro, "fail");

            var sb = new StringBuilder();
            sb.Append("执行完成：成功 ").Append(ok).Append(" 条，失败 ").Append(fail).Append(" 条");
            if (ro["results"] is JsonArray results)
            {
                foreach (var n in results)
                {
                    if (n is not JsonObject r) continue;
                    if (BoolOf(r, "ok"))
                    {
                        sb.Append("\n  ✓ ").Append(AStr(r, "op")).Append(' ').Append(AStr(r, "title"));
                        var rid = AStr(r, "id");
                        if (rid.Length > 0) sb.Append("  id=").Append(rid);
                    }
                    else
                    {
                        sb.Append("\n  ✗ ").Append(AStr(r, "op")).Append(" 失败：").Append(AStr(r, "error"));
                    }
                }
            }
            sb.Append("\n\n").Append(ro.ToJsonString(JsonPretty));
            return ToolText(sb.ToString(), fail > 0);
        }

        // ───────────────────────── 参数小工具 ─────────────────────────

        static string AStr(JsonObject o, string key)
        {
            if (o == null || !o.TryGetPropertyValue(key, out var n) || n == null) return "";
            if (n is JsonValue v)
            {
                if (v.TryGetValue<string>(out var s)) return s ?? "";
                return v.ToString();
            }
            return n.ToString();
        }

        static int AInt(JsonObject o, string key, int def, int min, int max)
        {
            if (o == null || !o.TryGetPropertyValue(key, out var n) || n is not JsonValue v) return def;
            try
            {
                if (v.TryGetValue<int>(out var i)) return Math.Min(Math.Max(i, min), max);
                if (v.TryGetValue<double>(out var d)) return Math.Min(Math.Max((int)d, min), max);
                if (v.TryGetValue<string>(out var s) && int.TryParse(s, out var p)) return Math.Min(Math.Max(p, min), max);
            }
            catch { }
            return def;
        }

        static bool ABool(JsonObject o, string key)
            => o != null && o.TryGetPropertyValue(key, out var n) && n is JsonValue v && v.TryGetValue<bool>(out var b) && b;

        static bool BoolOf(JsonObject o, string key)
            => o != null && o.TryGetPropertyValue(key, out var n) && n is JsonValue v && v.TryGetValue<bool>(out var b) && b;

        static int IntOf(JsonObject o, string key)
        {
            if (o == null || !o.TryGetPropertyValue(key, out var n) || n is not JsonValue v) return 0;
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<double>(out var d)) return (int)d;
            return 0;
        }

        static string Clip(string s, int max)
        {
            s ??= "";
            return s.Length <= max ? s : s.Substring(0, max) + "…（已截断）";
        }

        // ───────────────────────── 工具声明 ─────────────────────────

        const string ToolsJson = @"[
  {
    ""name"": ""kb_search"",
    ""description"": ""检索本地知识库（工作台已入库的文档），返回最相关的文本片段，每条含来源文档、片段序号、来源文件夹、相似度分数和正文。只检索不生成，适合确认资料里有没有、原文怎么说。"",
    ""inputSchema"": {
      ""type"": ""object"",
      ""properties"": {
        ""q"": { ""type"": ""string"", ""description"": ""检索问题或关键词，自然语言即可"" },
        ""top"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 20, ""description"": ""返回条数，默认 5"" },
        ""folder"": { ""type"": ""string"", ""description"": ""可选：限定来源文件夹名"" }
      },
      ""required"": [""q""],
      ""additionalProperties"": false
    }
  },
  {
    ""name"": ""kb_ask"",
    ""description"": ""在本地知识库里检索，并用工作台配置的问答模型生成带 [1][2] 引用的回答。较慢（可能 10–60 秒）；未配置问答模型时只返回检索片段与说明。"" ,
    ""inputSchema"": {
      ""type"": ""object"",
      ""properties"": {
        ""q"": { ""type"": ""string"", ""description"": ""要回答的问题"" },
        ""top"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 20, ""description"": ""检索片段数，默认 5"" },
        ""folder"": { ""type"": ""string"", ""description"": ""可选：限定来源文件夹名"" }
      },
      ""required"": [""q""],
      ""additionalProperties"": false
    }
  },
  {
    ""name"": ""kb_import"",
    ""description"": ""把一个或多个本机绝对路径（文件或文件夹，文件夹递归扫描）导入知识库并切块向量化；同名文档自动跳过。支持 md/txt/html/pdf/docx/xlsx/epub/csv/json/log/rst/adoc。PDF 导入前会检测文本型/扫描型/混合型：扫描页需 ocr=true（OCR 识别：本地 Windows OCR 或设置里的 OCR 接口）或 vision=true（AI 图片识别：多模态问答模型），ocr 与 vision 互斥；可用 pages 限定扫描页范围（如 ""1-3,5"" / ""前3页""，留空=全部，文本型不受影响）。未开识别时：整本扫描型 PDF 不报错，按「仅文件名/格式/页数」入库（之后开识别同名重新导入会自动替换）；混合型只入文本页并返回 skipped_pages。单页识别失败会跳过继续，结果含 failed_pages / note；全部扫描页失败才报错。图片同理；音视频需 asr=true 且已装 ASR 能力模块。其他不支持的格式也会入库，但仅记录文件名、格式和大小（不解析内容，结果 kind=meta，可用 index_other=false 关闭）。同名文档去重：识别参数（识别方式 / 引擎 / 扫描页范围）或文件大小没变时跳过；发生变化时不直接替换，而是在结果 conflicts 里列出（name / change / old / new，skipped 计入），确认后带 replace=true 再调用一次即可重新识别并替换旧文档（结果 replaced 为替换数量，先入库成功再删除旧文档）。可能较慢（数分钟）。"",
    ""inputSchema"": {
      ""type"": ""object"",
      ""properties"": {
        ""paths"": { ""type"": ""array"", ""items"": { ""type"": ""string"" }, ""description"": ""要导入的文件或文件夹绝对路径列表"" },
        ""ocr"": { ""type"": ""boolean"", ""description"": ""对图片/扫描型 PDF 启用 OCR 识别（本地 Windows OCR 或设置中的高精度 OCR 接口，默认 false；与 vision 互斥）"" },
        ""vision"": { ""type"": ""boolean"", ""description"": ""对图片/扫描型 PDF 启用 AI 图片识别（多模态问答模型，默认 false；与 ocr 互斥）"" },
        ""asr"": { ""type"": ""boolean"", ""description"": ""对音频/视频启用 ASR 转写（默认 false）"" },
        ""pages"": { ""type"": ""string"", ""description"": ""扫描页范围（仅 PDF 且开启 ocr/vision 时生效）：留空=全部；支持 ""1-3,5,8-"" 或 ""前3页"""" },
        ""replace"": { ""type"": ""boolean"", ""description"": ""同名文档的识别方式 / OCR 引擎 / 扫描页范围 / 文件大小发生变化时，是否直接按新参数重新识别并替换旧文档。默认 false：不替换，在结果 conflicts 里列出变化（含 change 说明），确认后带 replace=true 再调用一次即可"" },
        ""index_other"": { ""type"": ""boolean"", ""description"": ""其他不支持的格式只记文件名和格式入库，默认 true"" }
      },
      ""required"": [""paths""],
      ""additionalProperties"": false
    }
  },
  {
    ""name"": ""kb_status"",
    ""description"": ""查看本地知识库状态：文档数、分块数、向量模型与问答模型是否就绪、向量维数、索引是否与当前模型匹配、数据目录。"",
    ""inputSchema"": { ""type"": ""object"", ""properties"": {}, ""additionalProperties"": false }
  },
  {
    ""name"": ""kb_docs"",
    ""description"": ""列出知识库中的文档（名称、类型、大小、分块数、来源文件夹、标签、源文件是否缺失）。可按 folder 过滤、用 limit 控制返回条数（默认 100，最大 500）。"",
    ""inputSchema"": {
      ""type"": ""object"",
      ""properties"": {
        ""folder"": { ""type"": ""string"", ""description"": ""可选：只看某个来源文件夹"" },
        ""limit"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 500, ""description"": ""最多返回多少条，默认 100"" }
      },
      ""additionalProperties"": false
    }
  },
  {
    ""name"": ""todo_list"",
    ""description"": ""读取工作台的待办与日程：返回全部任务（id、标题、kind：todo/event、due/start 时间、子项 subs、备注、是否完成 done、创建时间）以及回收站数量。只读。"",
    ""inputSchema"": { ""type"": ""object"", ""properties"": {}, ""additionalProperties"": false }
  },
  {
    ""name"": ""todo_apply"",
    ""description"": ""对待办日程执行一批操作（与 data\\inbox.json 投递箱同一套 op，界面实时刷新）。add 新建待办或日程（title 必填；kind=todo 用 due，kind=event 用 start；可带 subs 子项、note、files）；done 标记完成/取消完成（done:false 取消，子项一并处理）；update 修改标题、时间、备注、kind、子项；del 移入回收站（不物理删除）。用 id 或 match（按标题精确/包含模糊匹配；多条命中会报错并要求改用 id）定位任务。返回逐条回执（成功/失败、id、失败原因）。"",
    ""inputSchema"": {
      ""type"": ""object"",
      ""properties"": {
        ""ops"": {
          ""type"": ""array"",
          ""description"": ""操作列表，按顺序执行；单次最多 200 条"",
          ""items"": {
            ""type"": ""object"",
            ""required"": [""op""],
            ""properties"": {
              ""op"": { ""type"": ""string"", ""enum"": [""add"", ""done"", ""update"", ""del""], ""description"": ""操作类型"" },
              ""id"": { ""type"": ""string"", ""description"": ""任务 id（与 match 二选一）"" },
              ""match"": { ""type"": ""string"", ""description"": ""按标题模糊匹配（精确优先，其次包含；命中多条会报错）"" },
              ""title"": { ""type"": ""string"", ""description"": ""add 必填；update 时表示改名"" },
              ""kind"": { ""type"": ""string"", ""enum"": [""todo"", ""event""], ""description"": ""todo=待办，event=日程"" },
              ""due"": { ""type"": ""string"", ""description"": ""截止时间，如 2026-12-20 18:00"" },
              ""start"": { ""type"": ""string"", ""description"": ""日程开始时间，如 2026-12-21 09:00"" },
              ""subs"": { ""type"": ""array"", ""items"": { ""type"": ""string"" }, ""description"": ""子项标题列表"" },
              ""note"": { ""type"": ""string"", ""description"": ""备注"" },
              ""done"": { ""type"": ""boolean"", ""description"": ""仅 done 操作使用：false 表示取消完成"" },
              ""files"": {
                ""type"": ""array"",
                ""description"": ""附件列表（仅展示用）"",
                ""items"": {
                  ""type"": ""object"",
                  ""properties"": {
                    ""name"": { ""type"": ""string"" },
                    ""path"": { ""type"": ""string"" }
                  }
                }
              }
            }
          }
        }
      },
      ""required"": [""ops""],
      ""additionalProperties"": false
    }
  }
]";

        // ───────────────────────── 回环 HTTP 客户端 ─────────────────────────

        sealed class ApiClient
        {
            readonly string _root;
            readonly HttpClient _http;

            public ApiClient(string root)
            {
                _root = root;
                var handler = new SocketsHttpHandler
                {
                    UseProxy = false,
                    AllowAutoRedirect = false,
                    ConnectTimeout = TimeSpan.FromSeconds(3),
                };
                _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            }

            (int port, string token) ReadEndpoint()
            {
                var f = Path.Combine(_root, "data", "api.json");
                if (!File.Exists(f))
                    throw new ToolException("本地 AI 工作台没在运行：找不到 " + f + "。请先启动「本地AI工作台.exe」（启动后会自动生成该文件）。");
                try
                {
                    var o = JsonNode.Parse(File.ReadAllText(f, Encoding.UTF8)) as JsonObject;
                    int port = 0;
                    if (o?["port"] is JsonValue pv)
                    {
                        if (!pv.TryGetValue<int>(out port) && pv.TryGetValue<string>(out var ps)) int.TryParse(ps, out port);
                    }
                    var token = o?["token"] is JsonValue tv ? tv.ToString() : "";
                    if (port <= 0 || string.IsNullOrEmpty(token)) throw new Exception("缺少 port 或 token");
                    return (port, token);
                }
                catch (ToolException) { throw; }
                catch (Exception ex)
                {
                    throw new ToolException("data\\api.json 无法解析（" + ex.Message + "）。请重启「本地AI工作台.exe」重新生成。");
                }
            }

            public async Task<JsonNode> CallAsync(string method, string pathAndQuery, JsonNode body, int timeoutSec, CancellationToken ct)
            {
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    var (port, token) = ReadEndpoint();
                    var url = "http://127.0.0.1:" + port + pathAndQuery;
                    using var req = new HttpRequestMessage(new HttpMethod(method), url);
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    if (body != null) req.Content = new StringContent(body.ToJsonString(JsonOpts), Encoding.UTF8, "application/json");
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
                    try
                    {
                        using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
                        var text = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                        JsonNode node = null;
                        try { node = JsonNode.Parse(text); } catch { }

                        // 工作台重启后端口和 token 都会变：401 或连接失败时重读 api.json 再试一次
                        if (resp.StatusCode == HttpStatusCode.Unauthorized && attempt == 0) continue;

                        if (!resp.IsSuccessStatusCode)
                        {
                            var err = (node as JsonObject)?["error"]?.ToString();
                            throw new ToolException(err ?? ("工作台返回 HTTP " + (int)resp.StatusCode + "：" + Clip(text, 300)));
                        }
                        return node ?? throw new ToolException("工作台返回的不是 JSON：" + Clip(text, 300));
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new ToolException("工作台接口超时（" + timeoutSec + " 秒）：" + pathAndQuery);
                    }
                    catch (HttpRequestException ex)
                    {
                        if (attempt == 0) continue;
                        throw new ToolException("连不上本地 AI 工作台（127.0.0.1 回环端口未监听）。请确认「本地AI工作台.exe」正在运行。（" + ex.Message + "）");
                    }
                    catch (IOException ex)
                    {
                        if (attempt == 0) continue;
                        throw new ToolException("与本地 AI 工作台通信失败：" + ex.Message);
                    }
                }
                throw new ToolException("工作台接口调用失败（已重试一次）");
            }
        }
    }
}
