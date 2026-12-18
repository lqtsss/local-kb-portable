using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using Workbench;
using Workbench.Contracts;

sealed class SyncProgress<T> : IProgress<T>
{
    readonly Action<T> _a;
    public SyncProgress(Action<T> a) { _a = a; }
    public void Report(T v) => _a(v);
}

static class Program
{
    static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        var cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "status";
        var kb = LocalKb.Instance;
        var sw = Stopwatch.StartNew();
        if (!await kb.EnsureInitializedAsync())
        {
            Console.WriteLine("INIT FAIL: " + kb.LastError);
            return 1;
        }
        Console.WriteLine($"[init {sw.ElapsedMilliseconds}ms] root={Paths.Root} db={kb.DbPath}");

        switch (cmd)
        {
            case "status":
                PrintStatus(kb);
                break;
            case "docs":
                {
                    var docs = kb.GetDocs();
                    Console.WriteLine($"docs={docs.Items.Count} pending={string.Join(",", docs.Pending)}");
                    foreach (var d in docs.Items)
                        Console.WriteLine($"  {d.Name} [{d.Type}] chunks={d.Chunks} folder={d.Folder} tags={d.TagsText} missing={d.Missing}");
                    break;
                }
            case "rebuild":
                {
                    int lastPct = -1;
                    var prog = new SyncProgress<(int done, int total)>(p =>
                    {
                        if (p.total <= 0) return;
                        int pct = p.done * 100 / p.total;
                        if (pct >= lastPct + 5 || p.done == p.total)
                        {
                            lastPct = pct;
                            Console.WriteLine($"  embed {p.done}/{p.total} ({pct}%) {sw.Elapsed.TotalSeconds:F1}s");
                        }
                    });
                    var sw2 = Stopwatch.StartNew();
                    await kb.RebuildEmbeddingsAsync(prog);
                    Console.WriteLine($"rebuild done in {sw2.Elapsed.TotalSeconds:F1}s");
                    PrintStatus(kb);
                    break;
                }
            case "search":
                {
                    var q = args.Length > 1 ? args[1] : "考试";
                    int top = args.Length > 2 ? int.Parse(args[2]) : 5;
                    string folder = args.Length > 3 ? args[3] : "";
                    for (int round = 0; round < 2; round++)
                    {
                        var t = Stopwatch.StartNew();
                        var r = kb.Search(q, top, folder);
                        t.Stop();
                        if (round == 0) Console.WriteLine($"[search '{q}' top={top} {t.ElapsedMilliseconds}ms] hits={r.Hits.Count}");
                    }
                    var res = kb.Search(q, top, folder);
                    foreach (var h in res.Hits)
                    {
                        var one = (h.Content ?? "").Replace("\n", " ");
                        Console.WriteLine($"  score={h.Score:0.0000} {h.Doc} #{h.Chunk} [{h.Folder}]");
                        Console.WriteLine("      " + (one.Length > 100 ? one.Substring(0, 100) : one));
                    }
                    break;
                }
            case "ask":
                {
                    var a = await kb.AskAsync(args.Length > 1 ? args[1] : "考试", 5, "");
                    Console.WriteLine("ANSWER: " + a.Answer);
                    Console.WriteLine("HITS: " + a.Hits.Count);
                    break;
                }
            case "import":
                {
                    var opt = new ImportOptions();
                    var pathsArg = new List<string>();
                    for (int i = 1; i < args.Length; i++)
                    {
                        var a = args[i];
                        if (a == "--ocr") opt.UseOcr = true;
                        else if (a == "--vision") opt.UseAiVision = true;
                        else if (a == "--asr") opt.UseAsr = true;
                        else if (a == "--pages" && i + 1 < args.Length) opt.ScanPages = args[++i];
                        else if (a == "--replace") opt.ReplaceOnChange = true;
                        else pathsArg.Add(a);
                    }
                    var r = await kb.ImportPathsAsync(pathsArg, opt, new SyncProgress<string>(Console.WriteLine));
                    Console.WriteLine(r.ToJsonString());
                    break;
                }
            case "config":
                {
                    Console.WriteLine(System.IO.File.ReadAllText(Paths.ModelsConfigFile));
                    break;
                }
            case "discover":
                {
                    var d = kb.DiscoverModels();
                    Console.WriteLine($"ollama online={d.OllamaOnline} models=[{string.Join(", ", d.OllamaModels)}]");
                    foreach (var x in d.External)
                        Console.WriteLine($"  external name={x.Name} label={x.Label} dim={x.Dim} pooling={x.Pooling} tokenizer={x.Tokenizer} prefix={(x.QueryPrefix == "" ? "(none)" : x.QueryPrefix.Replace("\n", "\\n"))} dir={x.Dir}");
                    break;
                }
            case "test-embed":
                {
                    var cfg = ModelConfigStore.Load();
                    var dim = await kb.TestEmbeddingAsync(cfg.Embed.ActiveProfile);
                    Console.WriteLine("embed test dim=" + dim);
                    break;
                }
            case "onnx-info":
                {
                    var path = args.Length > 1 ? args[1] : "model.onnx";
                    using var sess = new InferenceSession(path);
                    foreach (var kv in sess.InputMetadata)
                        Console.WriteLine($"IN  {kv.Key} type={kv.Value.ElementType} dims=[{string.Join(",", kv.Value.Dimensions)}]");
                    foreach (var kv in sess.OutputMetadata)
                        Console.WriteLine($"OUT {kv.Key} type={kv.Value.ElementType} dims=[{string.Join(",", kv.Value.Dimensions)}]");
                    break;
                }
            case "bench-chunks":
                {
                    var dir = args[1];
                    int count = args.Length > 2 ? int.Parse(args[2]) : 16;
                    var meta = System.Text.Json.Nodes.JsonNode.Parse(System.IO.File.ReadAllText(System.IO.Path.Combine(dir, "meta.json"), Encoding.UTF8))?.AsObject();
                    var prof = new ModelProfile
                    {
                        Id = "onnx:test", Kind = "onnx", Dir = dir, Model = System.IO.Path.GetFileName(dir),
                        Dim = meta?["dim"]?.GetValue<int>() ?? 0,
                        Pooling = meta?["pooling"]?.GetValue<string>() ?? "cls",
                        QueryPrefix = meta?["query_prefix"]?.GetValue<string>() ?? "",
                    };
                    var texts = new List<string>();
                    using (var db = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + kb.DbPath + ";Mode=ReadOnly"))
                    {
                        db.Open();
                        using var qcmd = db.CreateCommand();
                        qcmd.CommandText = "SELECT text FROM chunks ORDER BY length(text) DESC LIMIT $n";
                        qcmd.Parameters.AddWithValue("$n", count);
                        using var rd = qcmd.ExecuteReader();
                        while (rd.Read()) texts.Add(rd.GetString(0));
                    }
                    using var prov = EmbeddingProviderFactory.Create(prof, Paths.Root);
                    var swB = Stopwatch.StartNew();
                    var vecs = prov.Embed(texts, (d, t) => { if (d == t || d % 8 == 0) Console.WriteLine($"  bench {d}/{t} {swB.ElapsedMilliseconds}ms"); });
                    swB.Stop();
                    Console.WriteLine($"bench chunks={texts.Count} avgLen={(texts.Count > 0 ? texts.Average(s => s.Length) : 0):F0} dim={(vecs.Length > 0 ? vecs[0].Length : 0)} total={swB.ElapsedMilliseconds}ms avg={(texts.Count > 0 ? (double)swB.ElapsedMilliseconds / texts.Count : 0):F0}ms/chunk");
                    break;
                }
            case "tok":
                {
                    var dir = args[1];
                    var text = args.Length > 2 ? args[2] : "测试";
                    using var q = QwenBpeEmbedder.FromPath(System.IO.Path.Combine(dir, "model.onnx"), System.IO.Path.Combine(dir, "tokenizer.json"));
                    var toks = q.DebugTokenize(text);
                    Console.WriteLine($"tokens={toks.Count}");
                    foreach (var (id, tok) in toks) Console.WriteLine($"  {id}\t{tok}");
                    break;
                }
            case "embed-vec":
                {
                    var dir = args[1];
                    var text = args.Length > 2 ? args[2] : "测试";
                    var meta = System.Text.Json.Nodes.JsonNode.Parse(System.IO.File.ReadAllText(System.IO.Path.Combine(dir, "meta.json"), Encoding.UTF8))?.AsObject();
                    var prof = new ModelProfile
                    {
                        Id = "onnx:test", Kind = "onnx", Dir = dir, Model = System.IO.Path.GetFileName(dir),
                        Dim = meta?["dim"]?.GetValue<int>() ?? 0,
                        Pooling = meta?["pooling"]?.GetValue<string>() ?? "cls",
                        QueryPrefix = meta?["query_prefix"]?.GetValue<string>() ?? "",
                    };
                    using var prov = EmbeddingProviderFactory.Create(prof, Paths.Root);
                    var repeat = args.Length > 3 ? int.Parse(args[3]) : 1;
                    var swE = Stopwatch.StartNew();
                    var v = prov.Embed(new[] { text })[0];
                    swE.Stop();
                    Console.WriteLine($"TIME first={swE.ElapsedMilliseconds}ms repeat={repeat}");
                    Console.WriteLine("VEC " + v.Length);
                    Console.WriteLine(string.Join(",", v.Select(x => x.ToString("R", System.Globalization.CultureInfo.InvariantCulture))));
                    var swQ = Stopwatch.StartNew();
                    float[] qv = null;
                    for (int i = 0; i < repeat; i++) qv = prov.EmbedQuery(text)[0];
                    swQ.Stop();
                    Console.WriteLine($"TIME query x{repeat}: total={swQ.ElapsedMilliseconds}ms avg={(double)swQ.ElapsedMilliseconds / repeat:F0}ms");
                    Console.WriteLine("QVEC " + qv.Length);
                    Console.WriteLine(string.Join(",", qv.Select(x => x.ToString("R", System.Globalization.CultureInfo.InvariantCulture))));
                    break;
                }
            default:
                Console.WriteLine("commands: status | docs | rebuild | search <q> [top] [folder] | ask <q> | import <paths...> [--ocr | --vision] [--pages 1-3,5] [--asr] | config | test-embed | discover | onnx-info <file> | embed-vec <modeldir> <text>");
                break;
        }
        kb.Dispose();
        return 0;
    }

    static void PrintStatus(LocalKb kb)
    {
        var st = kb.GetStatus();
        Console.WriteLine($"status: docs={st.Stats.Docs} chunks={st.Stats.Chunks} embedDim={st.EmbedDim} indexMatched={st.IndexMatched}");
        Console.WriteLine($"  note: {st.IndexNote}");
        foreach (var p in st.Providers)
            Console.WriteLine($"  provider [{p.Kind}] {p.Label} | {p.Base} | {p.Model} | ready={p.Ready} inUse={p.InUse} | {p.Note}");
    }
}
