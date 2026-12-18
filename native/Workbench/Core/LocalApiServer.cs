using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Workbench.Contracts;

namespace Workbench
{
    /// <summary>
    /// 本机回环 HTTP 端点（只绑 127.0.0.1 随机端口 + 随机 token）。
    /// 外部 Agent 的 MCP 适配器 / 脚本只走这里，所有知识库与待办读写都回到本进程（唯一模型与数据所有者）。
    /// 端口与 token 写在 data\api.json：{"app":"workbench","pid":...,"port":...,"token":"...","started":"..."}。
    /// 待办操作需要挂在 UI 线程上，所以由 App 注入 TodosProvider / TodosApplier。
    /// </summary>
    public sealed class LocalApiServer : IDisposable
    {
        public const string AppTag = "workbench";
        public const string EndpointFileName = "api.json";
        public static string EndpointFile => Path.Combine(Paths.DataDir, EndpointFileName);

        static readonly JsonSerializerOptions JsonOut = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        static readonly object LogLock = new();
        const int MaxHeaderBytes = 64 * 1024;
        const int MaxBodyBytes = 4 * 1024 * 1024;

        TcpListener _listener;
        CancellationTokenSource _cts;
        Task _acceptLoop;
        string _token;

        public int Port { get; private set; }
        public string Token => _token;

        /// <summary>在 UI 线程上生成待办快照（{"tasks":[...],"trash":[...],...}）。</summary>
        public Func<JsonObject> TodosProvider { get; set; }
        /// <summary>在 UI 线程上执行 Inbox.Apply，返回结果 JSON。</summary>
        public Func<JsonArray, JsonObject> TodosApplier { get; set; }

        public bool Running => _listener != null;

        public void Start()
        {
            if (_listener != null) return;
            Directory.CreateDirectory(Paths.DataDir);
            _token = NewToken();
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start(32);
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _cts = new CancellationTokenSource();
            WriteEndpoint();
            _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }

        public void Dispose()
        {
            try { _cts?.Cancel(); } catch { }
            try { _listener?.Stop(); } catch { }
            try { DeleteEndpointIfMine(); } catch { }
            try { _cts?.Dispose(); } catch { }
            _listener = null;
            _cts = null;
        }

        static string NewToken()
        {
            var bytes = new byte[24];
            using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        void WriteEndpoint()
        {
            var obj = new JsonObject
            {
                ["app"] = AppTag,
                ["pid"] = Environment.ProcessId,
                ["port"] = Port,
                ["token"] = _token,
                ["started"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            };
            var path = EndpointFile;
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, obj.ToJsonString(JsonOut), new UTF8Encoding(false));
            File.Move(tmp, path, true);
        }

        void DeleteEndpointIfMine()
        {
            try
            {
                if (!File.Exists(EndpointFile)) return;
                var o = JsonNode.Parse(File.ReadAllText(EndpointFile, Encoding.UTF8)) as JsonObject;
                if (o == null) return;
                if ((string)o["app"] != AppTag) return;
                if (o["pid"] is JsonValue pv && pv.TryGetValue<int>(out var pid) && pid != Environment.ProcessId) return;
                File.Delete(EndpointFile);
            }
            catch { }
        }

        static void Log(string msg)
        {
            try
            {
                lock (LogLock)
                    File.AppendAllText(Path.Combine(Paths.DataDir, "app.log"),
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  [api] " + msg + Environment.NewLine);
            }
            catch { }
        }

        // ───────────────────────── 连接与 HTTP 解析 ─────────────────────────

        async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (SocketException) { if (ct.IsCancellationRequested) break; continue; }
                catch (Exception ex) { Log("accept: " + ex.Message); continue; }
                _ = Task.Run(() => HandleClientAsync(client, ct));
            }
        }

        sealed class Request
        {
            public string Method = "";
            public string Path = "";
            public Dictionary<string, string> Query = new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, string> Headers = new(StringComparer.OrdinalIgnoreCase);
            public string Body = "";
            public string BodyError = "";
        }

        async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            try
            {
                client.NoDelay = true;
                using (client)
                using (var stream = client.GetStream())
                {
                    var req = await ReadRequestAsync(stream, ct).ConfigureAwait(false);
                    if (req == null) return;

                    int status = 200;
                    JsonNode body;

                    if (!Authorized(req))
                    {
                        status = 401;
                        body = Err("未授权：缺少或错误的 token（读取 data\\api.json 的 Bearer 凭据）");
                    }
                    else
                    {
                        try
                        {
                            (status, body) = await RouteAsync(req, ct).ConfigureAwait(false);
                        }
                        catch (ApiException ex) { status = 500; body = Err(ex.Message); }
                        catch (ArgumentException ex) { status = 400; body = Err(ex.Message); }
                        catch (FileNotFoundException ex) { status = 400; body = Err(ex.Message); }
                        catch (NotSupportedException ex) { status = 400; body = Err(ex.Message); }
                        catch (OperationCanceledException) { status = 499; body = Err("已取消"); }
                        catch (Exception ex) { status = 500; body = Err(ex.Message); Log("route " + req.Method + " " + req.Path + ": " + ex.Message); }
                    }

                    await WriteResponseAsync(stream, status, body, ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                if (!(ex is OperationCanceledException) && !(ex is IOException) && !(ex is SocketException))
                    Log("client: " + ex.Message);
            }
        }

        bool Authorized(Request req)
        {
            if (string.IsNullOrEmpty(_token)) return false;
            if (!req.Headers.TryGetValue("Authorization", out var auth)) return false;
            auth = auth.Trim();
            if (!auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return false;
            var got = auth.Substring(7).Trim();
            if (got.Length != _token.Length) return false;
            int diff = 0;
            for (int i = 0; i < got.Length; i++) diff |= got[i] ^ _token[i];
            return diff == 0;
        }

        static async Task<Request> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
        {
            var buf = new byte[8192];
            using var ms = new MemoryStream();
            int headerEnd = -1;
            while (headerEnd < 0)
            {
                if (ms.Length > MaxHeaderBytes) return null;
                int n = await stream.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false);
                if (n <= 0) return null;
                ms.Write(buf, 0, n);
                var arr = ms.GetBuffer();
                int len = (int)ms.Length;
                for (int i = Math.Max(0, len - n - 3); i + 3 < len; i++)
                {
                    if (arr[i] == 13 && arr[i + 1] == 10 && arr[i + 2] == 13 && arr[i + 3] == 10) { headerEnd = i; break; }
                }
            }

            var all = ms.ToArray();
            var head = Encoding.ASCII.GetString(all, 0, headerEnd);
            var lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0) return null;

            var first = lines[0].Split(' ');
            if (first.Length < 2) return null;
            var req = new Request { Method = first[0].ToUpperInvariant() };
            var rawTarget = first[1];
            int qi = rawTarget.IndexOf('?');
            req.Path = qi >= 0 ? rawTarget.Substring(0, qi) : rawTarget;
            if (qi >= 0)
            {
                foreach (var kv in rawTarget.Substring(qi + 1).Split('&'))
                {
                    if (kv.Length == 0) continue;
                    int eq = kv.IndexOf('=');
                    var k = eq >= 0 ? kv.Substring(0, eq) : kv;
                    var v = eq >= 0 ? kv.Substring(eq + 1) : "";
                    req.Query[Uri.UnescapeDataString(k.Replace('+', ' '))] = Uri.UnescapeDataString(v.Replace('+', ' '));
                }
            }

            for (int i = 1; i < lines.Length; i++)
            {
                int c = lines[i].IndexOf(':');
                if (c <= 0) continue;
                req.Headers[lines[i].Substring(0, c).Trim()] = lines[i].Substring(c + 1).Trim();
            }

            int contentLength = 0;
            if (req.Headers.TryGetValue("Content-Length", out var cl) && !int.TryParse(cl, out contentLength)) contentLength = -1;
            if (contentLength < 0 || contentLength > MaxBodyBytes) { req.BodyError = "请求体过大或长度非法"; return req; }

            int bodyStart = headerEnd + 4;
            int have = all.Length - bodyStart;
            if (have > contentLength) have = contentLength;
            var bodyBytes = new MemoryStream();
            if (have > 0) bodyBytes.Write(all, bodyStart, have);
            while (bodyBytes.Length < contentLength)
            {
                int need = (int)Math.Min(buf.Length, contentLength - bodyBytes.Length);
                int n = await stream.ReadAsync(buf, 0, need, ct).ConfigureAwait(false);
                if (n <= 0) break;
                bodyBytes.Write(buf, 0, n);
            }
            req.Body = Encoding.UTF8.GetString(bodyBytes.ToArray());
            return req;
        }

        static readonly byte[] StatusText = Encoding.ASCII.GetBytes("HTTP/1.1 ");
        static readonly byte[] CrLf = Encoding.ASCII.GetBytes("\r\n");

        static async Task WriteResponseAsync(NetworkStream stream, int status, JsonNode body, CancellationToken ct)
        {
            var payload = Encoding.UTF8.GetBytes(body == null ? "{}" : body.ToJsonString(JsonOut));
            var reason = status switch
            {
                200 => "OK",
                400 => "Bad Request",
                401 => "Unauthorized",
                404 => "Not Found",
                405 => "Method Not Allowed",
                503 => "Service Unavailable",
                _ => "Error",
            };
            var head = new StringBuilder();
            head.Append("HTTP/1.1 ").Append(status).Append(' ').Append(reason).Append("\r\n");
            head.Append("Content-Type: application/json; charset=utf-8\r\n");
            head.Append("Content-Length: ").Append(payload.Length).Append("\r\n");
            head.Append("Cache-Control: no-store\r\n");
            head.Append("Connection: close\r\n\r\n");
            var headBytes = Encoding.ASCII.GetBytes(head.ToString());
            await stream.WriteAsync(headBytes, 0, headBytes.Length, ct).ConfigureAwait(false);
            await stream.WriteAsync(payload, 0, payload.Length, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        static JsonObject Err(string msg) => new() { ["ok"] = false, ["error"] = msg ?? "" };

        // ───────────────────────── 路由 ─────────────────────────

        async Task<(int, JsonNode)> RouteAsync(Request req, CancellationToken ct)
        {
            var p = req.Path.TrimEnd('/');
            if (p.Length == 0) p = "/";
            bool get = req.Method == "GET";
            bool post = req.Method == "POST";

            switch (p)
            {
                case "/api/health":
                    if (!get) return (405, Err("只支持 GET"));
                    return (200, new JsonObject
                    {
                        ["ok"] = true,
                        ["app"] = AppTag,
                        ["pid"] = Environment.ProcessId,
                        ["port"] = Port,
                        ["version"] = "1",
                    });

                case "/api/status":
                    if (!get) return (405, Err("只支持 GET"));
                    return (200, JsonSerializer.SerializeToNode(await Api.StatusAsync(ct).ConfigureAwait(false), JsonOut));

                case "/api/docs":
                    if (!get) return (405, Err("只支持 GET"));
                    return (200, JsonSerializer.SerializeToNode(await Api.DocsAsync(ct).ConfigureAwait(false), JsonOut));

                case "/api/folders":
                {
                    if (!get) return (405, Err("只支持 GET"));
                    var fs = await Api.FoldersAsync(ct).ConfigureAwait(false);
                    var arr = new JsonArray();
                    foreach (var f in fs) arr.Add(new JsonArray(f.Name, f.Count));
                    return (200, new JsonObject { ["folders"] = arr });
                }

                case "/api/tags":
                {
                    if (!get) return (405, Err("只支持 GET"));
                    var ts = await Api.TagsAsync(ct).ConfigureAwait(false);
                    var arr = new JsonArray();
                    foreach (var t in ts) arr.Add(new JsonArray(t.Name, t.Count));
                    return (200, new JsonObject { ["tags"] = arr });
                }

                case "/api/search":
                {
                    if (!get) return (405, Err("只支持 GET"));
                    var q = Q(req, "q");
                    if (string.IsNullOrWhiteSpace(q)) return (400, Err("缺少参数 q"));
                    int top = Top(req, 5);
                    var folder = Q(req, "folder");
                    var dto = await Api.SearchAsync(q, top, folder ?? "", ct).ConfigureAwait(false);
                    return (200, JsonSerializer.SerializeToNode(dto, JsonOut));
                }

                case "/api/ask":
                {
                    if (!post) return (405, Err("只支持 POST"));
                    var (obj, bad) = ParseBodyObject(req);
                    if (bad != null) return (400, Err(bad));
                    var q = Str(obj, "q");
                    if (string.IsNullOrWhiteSpace(q)) return (400, Err("缺少参数 q"));
                    int top = Top(obj, "top", 5);
                    var folder = Str(obj, "folder") ?? "";
                    var dto = await Api.AskAsync(q, top, folder, ct).ConfigureAwait(false);
                    return (200, JsonSerializer.SerializeToNode(dto, JsonOut));
                }

                case "/api/import":
                {
                    if (!post) return (405, Err("只支持 POST"));
                    var (obj, bad) = ParseBodyObject(req);
                    if (bad != null) return (400, Err(bad));
                    var paths = new List<string>();
                    if (obj["paths"] is JsonArray pa)
                        foreach (var n in pa)
                            if (n != null) paths.Add(n.ToString());
                    else if (obj["path"] is JsonValue pv)
                        paths.Add(pv.ToString());
                    paths = paths.Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
                    if (paths.Count == 0) return (400, Err("缺少参数 paths（要导入的文件或文件夹绝对路径数组）"));
                    var opt = new ImportOptions
                    {
                        UseOcr = Bool(obj, "ocr"),
                        UseAiVision = Bool(obj, "vision") || Bool(obj, "ai_vision"),
                        UseAsr = Bool(obj, "asr"),
                        IndexOtherFiles = !obj.ContainsKey("index_other") || Bool(obj, "index_other"),
                        ScanPages = Str(obj, "pages") ?? "",
                        ReplaceOnChange = Bool(obj, "replace") || Bool(obj, "replace_on_change"),
                    };
                    var r = await Api.ImportAsync(paths, opt, null, ct).ConfigureAwait(false);
                    return (200, r);
                }

                case "/api/todos":
                {
                    if (get)
                    {
                        var provider = TodosProvider;
                        if (provider == null) return (503, Err("待办接口需要工作台界面正在运行"));
                        return (200, provider());
                    }
                    if (post)
                    {
                        var applier = TodosApplier;
                        if (applier == null) return (503, Err("待办接口需要工作台界面正在运行"));
                        if (!string.IsNullOrWhiteSpace(req.BodyError)) return (400, Err(req.BodyError));
                        JsonNode parsed;
                        try { parsed = JsonNode.Parse(req.Body); }
                        catch { return (400, Err("请求体不是 JSON")); }
                        JsonArray ops = null;
                        if (parsed is JsonArray a) ops = a;
                        else if (parsed is JsonObject o && o["ops"] is JsonArray inner) ops = inner;
                        if (ops == null) return (400, Err("请求体应为 ops 数组，或 {\"ops\":[…]}"));
                        if (ops.Count == 0) return (400, Err("ops 不能为空"));
                        if (ops.Count > 200) return (400, Err("单次最多 200 条操作"));
                        return (200, applier(ops));
                    }
                    return (405, Err("只支持 GET / POST"));
                }
            }

            return (404, Err("未知接口：" + req.Method + " " + req.Path));
        }

        static string Q(Request req, string key)
            => req.Query.TryGetValue(key, out var v) ? v : "";

        static int Top(Request req, int def)
            => int.TryParse(Q(req, "top"), out var n) ? Math.Min(Math.Max(n, 1), 50) : def;

        static int Top(JsonObject o, string key, int def)
        {
            if (o[key] is JsonValue v && v.TryGetValue<int>(out var n)) return Math.Min(Math.Max(n, 1), 50);
            if (o[key] is JsonValue v2 && v2.TryGetValue<double>(out var d)) return Math.Min(Math.Max((int)d, 1), 50);
            return def;
        }

        static string Str(JsonObject o, string key)
            => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? (s ?? "") : "";

        static bool Bool(JsonObject o, string key)
            => o[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

        static (JsonObject, string) ParseBodyObject(Request req)
        {
            if (!string.IsNullOrWhiteSpace(req.BodyError)) return (null, req.BodyError);
            if (string.IsNullOrWhiteSpace(req.Body)) return (new JsonObject(), null);
            try
            {
                var n = JsonNode.Parse(req.Body);
                if (n is JsonObject o) return (o, null);
                return (null, "请求体应为 JSON 对象");
            }
            catch { return (null, "请求体不是合法 JSON"); }
        }
    }
}
