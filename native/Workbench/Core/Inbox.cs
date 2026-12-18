using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Workbench
{
    /// <summary>
    /// 投递箱：AI 只需往 data\inbox.json 写一个数组，软件负责执行。
    /// 支持 op：add / done / update / del（del 只进回收站）。
    /// </summary>
    public static class Inbox
    {
        static readonly JsonSerializerOptions Write =
            new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };


        const string Schema = @"{
  ""$schema"": ""https://json-schema.org/draft/2020-12/schema"",
  ""title"": ""待办日程 · 投递箱"",
  ""description"": ""把要执行的操作写进 inbox.json，软件会自动执行并清空。"",
  ""oneOf"": [
    { ""type"": ""array"", ""items"": { ""$ref"": ""#/$defs/op"" } },
    { ""type"": ""object"", ""properties"": { ""_comment"": { ""type"": ""string"" }, ""ops"": { ""type"": ""array"", ""items"": { ""$ref"": ""#/$defs/op"" } } }, ""required"": [""ops""] }
  ],
  ""$defs"": {
    ""op"": {
      ""type"": ""object"",
      ""required"": [""op""],
      ""properties"": {
        ""op"":    { ""enum"": [""add"", ""done"", ""update"", ""del""], ""description"": ""操作类型"" },
        ""id"":    { ""type"": ""string"", ""description"": ""任务 id（与 match 二选一）"" },
        ""match"": { ""type"": ""string"", ""description"": ""按标题模糊匹配"" },
        ""title"": { ""type"": ""string"", ""description"": ""add 必填；update 时表示改名"" },
        ""kind"":  { ""enum"": [""todo"", ""event""], ""description"": ""todo=待办，event=日程"" },
        ""due"":   { ""type"": ""string"", ""description"": ""截止时间，如 2026-12-16 12:00"" },
        ""start"": { ""type"": ""string"", ""description"": ""日程开始时间"" },
        ""subs"":  { ""type"": ""array"", ""items"": { ""type"": ""string"" }, ""description"": ""子项列表"" },
        ""note"":  { ""type"": ""string"", ""description"": ""备注"" },
        ""done"":  { ""type"": ""boolean"", ""description"": ""done 操作：false 表示取消完成"" },
        ""files"": { ""type"": ""array"", ""items"": { ""type"": ""object"", ""properties"": { ""name"": { ""type"": ""string"" }, ""path"": { ""type"": ""string"" } } } }
      }
    }
  }
}";

        const string Example = @"[
  { ""op"": ""add"", ""title"": ""整理项目报告"", ""kind"": ""todo"", ""due"": ""2026-12-16 12:00"",
    ""subs"": [""整理数据"", ""撰写正文"", ""提交""], ""note"": ""提交到教学平台"" },

  { ""op"": ""add"", ""title"": ""例会"", ""kind"": ""event"", ""start"": ""2026-12-26 14:00"", ""note"": ""会议室 A"" },

  { ""op"": ""done"",   ""match"": ""整理项目报告"" },
  { ""op"": ""update"", ""match"": ""英语听力"", ""due"": ""2026-12-12 08:30"" },
  { ""op"": ""del"",    ""match"": ""过期事项"" }
]
";

        /// <summary>首次运行时把 schema 与示例写到 data 目录（纯文本，不参与编译）。</summary>
        public static void EnsureDocs(string dir)
        {
            try
            {
                var schema = Path.Combine(dir, "inbox.schema.json");
                if (!File.Exists(schema)) File.WriteAllText(schema, Schema);
                var example = Path.Combine(dir, "inbox.example.json");
                if (!File.Exists(example)) File.WriteAllText(example, Example);
                var inbox = Path.Combine(dir, "inbox.json");
                if (!File.Exists(inbox)) File.WriteAllText(inbox, "[]");
            }
            catch { }
        }

        public static readonly string[] Ops = { "add", "done", "update", "del" };

        /// <summary>读取 inbox.json（带重试，避免读到写了一半的文件）。</summary>
        public static JsonArray TryRead(string path)
        {
            for (int i = 0; i < 3; i++)
            {
                try
                {
                    if (!File.Exists(path)) return null;
                    var text = File.ReadAllText(path).Trim();
                    if (text.Length == 0 || text == "[]") return null;
                    var node = JsonNode.Parse(text);
                    // 兼容两种写法：纯数组，或 {"ops":[...], "_comment":"说明"}
                    if (node is JsonObject obj && obj["ops"] is JsonArray inner) node = inner;
                    if (node is JsonArray arr && arr.Count > 0) return arr;
                    return null;
                }
                catch
                {
                    // 不 Sleep：这里跑在 UI 线程上，睡 100ms×3 会让挂件卡顿
                    // 写坏的文件由调用方按「坏文件隔离」处理
                }
            }
            return null;
        }

        /// <summary>执行一批操作，返回结果 JSON。</summary>
        public static JsonObject Apply(TodoStore store, JsonArray ops)
        {
            var results = new JsonArray();
            int ok = 0, fail = 0;

            foreach (var node in ops)
            {
                if (node is not JsonObject op)
                {
                    results.Add(new JsonObject { ["ok"] = false, ["error"] = "不是对象" });
                    fail++;
                    continue;
                }

                var kind = (string)op["op"] ?? "";
                try
                {
                    switch (kind)
                    {
                        case "add":
                        {
                            var t = new TaskItem
                            {
                                Title = ((string)op["title"] ?? "").Trim(),
                                Kind = (string)op["kind"] == "event" ? "event" : "todo",
                                Due = Normalize((string)op["due"]),
                                Start = Normalize((string)op["start"]),
                                Note = (string)op["note"] ?? "",
                            };
                            if (string.IsNullOrEmpty(t.Title)) throw new Exception("title 不能为空");
                            if (op["subs"] is JsonArray subs)
                                foreach (var s in subs)
                                    if (s != null) t.Subs.Add(new SubItem { T = s.ToString().Trim() });
                            if (op["files"] is JsonArray files)
                                foreach (var f in files)
                                    if (f is JsonObject fo)
                                        t.Files.Add(new FileItem { Name = (string)fo["name"] ?? "", Path = (string)fo["path"] ?? "" });
                            if (t.IsEvent && string.IsNullOrEmpty(t.Start)) t.Start = t.Due;
                            if (!t.IsEvent) t.Start = "";
                            store.Add(t);
                            results.Add(new JsonObject { ["op"] = "add", ["ok"] = true, ["id"] = t.Id, ["title"] = t.Title });
                            ok++;
                            break;
                        }

                        case "done":
                        {
                            var t = FindOrError(store, op, out var errD);
                            if (t == null) throw new Exception(errD ?? "没匹配到任务");
                            bool want = !(op["done"] is JsonValue dv && dv.TryGetValue<bool>(out var b) && !b);
                            t.Done = want;
                            if (want) foreach (var s in t.Subs) s.Done = true;
                            store.Update(t);
                            results.Add(new JsonObject { ["op"] = "done", ["ok"] = true, ["id"] = t.Id, ["title"] = t.Title, ["done"] = t.Done });
                            ok++;
                            break;
                        }

                        case "update":
                        {
                            var t = FindOrError(store, op, out var errU);
                            if (t == null) throw new Exception(errU ?? "没匹配到任务");
                            if (op["title"] is JsonValue tv) t.Title = tv.ToString();
                            if (op["note"] is JsonValue nv) t.Note = nv.ToString();
                            if (op["due"] is JsonValue du) t.Due = Normalize(du.ToString());
                            if (op["start"] is JsonValue st) t.Start = Normalize(st.ToString());
                            if (op["kind"] is JsonValue kv) t.Kind = kv.ToString() == "event" ? "event" : "todo";
                            if (op["subs"] is JsonArray subs2)
                            {
                                var old = t.Subs.ToDictionary(x => x.T, x => x.Done);
                                t.Subs.Clear();
                                foreach (var s in subs2)
                                    if (s != null)
                                    {
                                        var name = s.ToString().Trim();
                                        t.Subs.Add(new SubItem { T = name, Done = old.TryGetValue(name, out var d) && d });
                                    }
                            }
                            store.Update(t);
                            results.Add(new JsonObject { ["op"] = "update", ["ok"] = true, ["id"] = t.Id, ["title"] = t.Title });
                            ok++;
                            break;
                        }

                        case "del":
                        {
                            var t = FindOrError(store, op, out var errDl);
                            if (t == null) throw new Exception(errDl ?? "没匹配到任务");
                            store.Delete(t.Id);
                            results.Add(new JsonObject { ["op"] = "del", ["ok"] = true, ["id"] = t.Id, ["title"] = t.Title });
                            ok++;
                            break;
                        }

                        default:
                            throw new Exception($"不认识的 op：{kind}（支持 {string.Join(", ", Ops)}）");
                    }
                }
                catch (Exception ex)
                {
                    results.Add(new JsonObject { ["op"] = kind, ["ok"] = false, ["error"] = ex.Message });
                    fail++;
                }
            }

            return new JsonObject
            {
                ["time"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                ["ok"] = ok,
                ["fail"] = fail,
                ["results"] = results,
            };
        }

        static TaskItem Find(TodoStore store, JsonObject op)
        {
            var t = FindOrError(store, op, out _);
            return t;
        }

        /// <summary>找到唯一一条任务；多条命中时报错，绝不瞎猜。</summary>
        static TaskItem FindOrError(TodoStore store, JsonObject op, out string error)
        {
            error = null;
            var id = (string)op["id"];
            if (!string.IsNullOrEmpty(id))
            {
                var byId = store.Find(id);
                if (byId != null) return byId;
                error = "没找到 id=" + id;
                return null;
            }

            var match = ((string)op["match"] ?? (string)op["title"] ?? "").Trim();
            if (match.Length == 0) { error = "缺少 id 或 match"; return null; }

            var all = store.Tasks.ToList();
            var exact = all.Where(t => t.Title == match).ToList();
            var hits = exact.Count > 0
                ? exact
                : all.Where(t => t.Title.Contains(match, StringComparison.OrdinalIgnoreCase)).ToList();

            if (hits.Count == 1) return hits[0];
            if (hits.Count == 0) { error = "没找到「" + match + "」"; return null; }

            // 命中多条：把候选列出来，让人/模型自己决定
            var names = string.Join(" / ", hits.Take(5).Select(t => t.Title + "(" + t.Id + ")"));
            error = "「" + match + "」匹配到 " + hits.Count + " 条：" + names + "，请改用 id 指定";
            return null;
        }

        static string Normalize(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "";
            return DateTime.TryParse(s.Trim(), out var d) ? d.ToString("yyyy-MM-ddTHH:mm:ss") : s.Trim();
        }

        public static void WriteJson(string path, JsonNode node)
        {
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, node.ToJsonString(Write));
            File.Move(tmp, path, true);
        }
    }
}