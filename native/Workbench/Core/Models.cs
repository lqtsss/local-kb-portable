using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Workbench
{
    public class SubItem
    {
        public string T { get; set; } = "";
        public bool Done { get; set; }
    }

    public class FileItem
    {
        public string Name { get; set; } = "";
        public string Path { get; set; } = "";
    }

    public class TaskItem
    {
        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public string Kind { get; set; } = "todo";      // todo / event
        public string Due { get; set; } = "";           // 2026-12-13T18:00:00
        public string Start { get; set; } = "";
        public List<SubItem> Subs { get; set; } = new();
        public List<FileItem> Files { get; set; } = new();
        public bool Done { get; set; }
        public string Note { get; set; } = "";
        public string Created { get; set; } = "";
        public string DeletedAt { get; set; } = "";

        public bool IsEvent => Kind == "event";

        public DateTime? WhenDate
        {
            get
            {
                var s = IsEvent ? (string.IsNullOrEmpty(Start) ? Due : Start) : Due;
                if (string.IsNullOrEmpty(s)) return null;
                return DateTime.TryParse(s, out var d) ? d : null;
            }
        }

        public int ProgressDone => Subs.Count == 0 ? (Done ? 1 : 0) : Subs.Count(x => x.Done);
        public int ProgressTotal => Subs.Count == 0 ? 1 : Subs.Count;
        public string ProgressText => $"{ProgressDone}/{ProgressTotal}";
        public double ProgressRatio => ProgressTotal == 0 ? 0 : (double)ProgressDone / ProgressTotal;

        public bool HasSubs => Subs.Count > 0;
        public System.Windows.Visibility ProgVis =>
            HasSubs ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
        public string SubsCountText => $"{Subs.Count} 子项";
        public bool HasFiles => Files.Count > 0;
        public string FilesCount => Files.Count.ToString();
        public bool HasNote => !string.IsNullOrWhiteSpace(Note);

        public System.Windows.Media.Brush RemainBrush
        {
            get
            {
                if (IsLate) return new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0x6B, 0x81));
                var d = WhenDate;
                if (d.HasValue && (d.Value - DateTime.Now).TotalDays <= 2)
                    return new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xB8, 0x6B));
                return new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x8A, 0x94, 0xA8));
            }
        }

        public bool IsLate => !Done && !IsEvent && WhenDate.HasValue && WhenDate.Value < DateTime.Now;

        // 界面状态（不写进 json）
        public bool IsExpanded { get; set; } = true;
        public string Chevron => IsExpanded ? "▾" : "▸";
        public System.Windows.Visibility SubsVisibility =>
            (IsExpanded && Subs.Count > 0) ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        public string TimeText
        {
            get
            {
                var d = WhenDate;
                return d.HasValue ? d.Value.ToString("HH:mm") : "";
            }
        }

        public System.Windows.Visibility TimeVisibility =>
            WhenDate.HasValue ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        public string RemainText
        {
            get
            {
                if (!WhenDate.HasValue) return IsEvent ? "日程" : "无期限";
                var span = WhenDate.Value - DateTime.Now;
                bool neg = span.TotalSeconds < 0;
                if (neg) span = span.Negate();
                string body;
                if (span.TotalDays >= 1) body = $"{(int)span.TotalDays}天{(int)(span.TotalHours % 24)}小时";
                else if (span.TotalHours >= 1) body = $"{(int)span.TotalHours}小时";
                else body = $"{Math.Max((int)span.TotalMinutes, 1)}分钟";
                return (neg ? "已逾期 " : "剩 ") + body;
            }
        }
    }

    /// <summary>数据层：读写和 Python 版完全一致的 todos.json。</summary>
    public class TodoStore
    {
        public string FilePath { get; }
        public ObservableCollection<TaskItem> Tasks { get; } = new();
        public ObservableCollection<TaskItem> Trash { get; } = new();

        static readonly JsonSerializerOptions Opts = new()
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            PropertyNameCaseInsensitive = true,
        };

        public TodoStore(string path)
        {
            FilePath = path;
            Load();
        }

        public static string DefaultPath(){
            // 工作台统一数据目录：<工作台根>\\data\\todos.json
            Directory.CreateDirectory(Paths.DataDir);
            return Paths.TodosFile;
        }

        /// <summary>数据变化通知（保存 / 重新加载后触发），主窗口待办页与悬浮窗据此同步刷新。</summary>
        public event Action Changed;
        void Notify() => Changed?.Invoke();

        public void Load()
        {
            Tasks.Clear();
            Trash.Clear();
            if (!File.Exists(FilePath))
            {
                // 第一次运行就把 data\todos.json 建出来（空任务），别让用户找不到数据文件
                try { Save(); } catch { }
                Notify();
                return;
            }
            string raw = null;
            try
            {
                raw = File.ReadAllText(FilePath);
                var root = JsonNode.Parse(raw)?.AsObject();
                if (root == null) throw new Exception("根节点不是对象");
                if (root["tasks"] is JsonArray ta)
                    foreach (var n in ta) if (FromNode(n) is TaskItem t) Tasks.Add(t);
                if (root["trash"] is JsonArray tr)
                    foreach (var n in tr) if (FromNode(n) is TaskItem t) Trash.Add(t);
                Notify();
            }
            catch (Exception ex)
            {
                // 关键：坏文件绝不能就这样被下一次 Save 覆盖掉
                // 先原样改名留存（.bad-时间戳），再重建空数据，并把错误写到日志
                TryQuarantine(raw, ex);
            }
        }


        /// <summary>坏文件隔离：改名成 todos.json.bad-yyyyMMdd-HHmmss 留存，避免被覆盖清零。</summary>
        void TryQuarantine(string raw, Exception ex)
        {
            try
            {
                var dir = Path.GetDirectoryName(FilePath);
                var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                var bad = Path.Combine(dir, Path.GetFileName(FilePath) + ".bad-" + stamp);
                try { File.Copy(FilePath, bad, true); } catch { }
                if (raw != null && raw.Length < 2000000)
                    try { File.WriteAllText(Path.Combine(dir, "todos.corrupt-" + stamp + ".txt"), raw); } catch { }
                File.AppendAllText(Path.Combine(dir, "app.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  [数据损坏] " + ex.Message +
                    "  → 原文已留存在 " + Path.GetFileName(bad) + Environment.NewLine);
            }
            catch { }
        }

        static TaskItem FromNode(JsonNode n)
        {
            if (n is not JsonObject o) return null;
            var t = new TaskItem
            {
                Id = (string)o["id"] ?? Guid.NewGuid().ToString("N")[..12],
                Title = (string)o["title"] ?? "",
                Kind = (string)o["kind"] ?? "todo",
                Due = (string)o["due"] ?? "",
                Start = (string)o["start"] ?? "",
                Note = (string)o["note"] ?? "",
                Done = (bool?)o["done"] ?? false,
                Created = (string)o["created"] ?? "",
                DeletedAt = (string)o["deleted_at"] ?? "",
            };
            if (o["subs"] is JsonArray subs)
                foreach (var s in subs)
                    if (s is JsonObject so)
                        t.Subs.Add(new SubItem { T = (string)so["t"] ?? "", Done = (bool?)so["done"] ?? false });
            if (o["files"] is JsonArray files)
                foreach (var f in files)
                    if (f is JsonObject fo)
                        t.Files.Add(new FileItem { Name = (string)fo["name"] ?? "", Path = (string)fo["path"] ?? "" });
            return t;
        }

        public void Save()
        {
            var root = new JsonObject
            {
                ["version"] = 1,
                ["tasks"] = new JsonArray(Tasks.Select(ToNode).ToArray()),
                ["trash"] = new JsonArray(Trash.Select(ToNode).ToArray()),
            };
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, root.ToJsonString(Opts));
            File.Move(tmp, FilePath, true);
            Notify();
        }

        static JsonNode ToNode(TaskItem t)
        {
            var o = new JsonObject
            {
                ["id"] = t.Id,
                ["title"] = t.Title,
                ["kind"] = t.Kind,
                ["due"] = t.Due ?? "",
                ["start"] = t.Start ?? "",
                ["subs"] = new JsonArray(t.Subs.Select(s => (JsonNode)new JsonObject { ["t"] = s.T, ["done"] = s.Done }).ToArray()),
                ["files"] = new JsonArray(t.Files.Select(f => (JsonNode)new JsonObject { ["name"] = f.Name, ["path"] = f.Path }).ToArray()),
                ["done"] = t.Done,
                ["note"] = t.Note ?? "",
                ["created"] = t.Created ?? "",
            };
            if (!string.IsNullOrEmpty(t.DeletedAt)) o["deleted_at"] = t.DeletedAt;
            return o;
        }

        public TaskItem Find(string id) => Tasks.FirstOrDefault(x => x.Id == id);

        public TaskItem Add(TaskItem t)
        {
            if (string.IsNullOrEmpty(t.Id)) t.Id = "t_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N")[..4];
            if (string.IsNullOrEmpty(t.Created)) t.Created = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss");
            Tasks.Add(t);
            Save();
            return t;
        }

        public void Update(TaskItem t) { Save(); }

        public void Delete(string id)
        {
            var t = Find(id);
            if (t == null) return;
            Tasks.Remove(t);
            t.DeletedAt = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss");
            Trash.Insert(0, t);
            while (Trash.Count > 200) Trash.RemoveAt(Trash.Count - 1);
            Save();
        }

        public void Restore(string id)
        {
            var t = Trash.FirstOrDefault(x => x.Id == id);
            if (t == null) return;
            Trash.Remove(t);
            t.DeletedAt = "";
            Tasks.Add(t);
            Save();
        }

        public void Purge(string id)
        {
            var t = Trash.FirstOrDefault(x => x.Id == id);
            if (t != null) { Trash.Remove(t); Save(); }
        }

        public void ToggleDone(string id)
        {
            var t = Find(id);
            if (t == null) return;
            t.Done = !t.Done;
            if (t.Done) foreach (var s in t.Subs) s.Done = true;
            Save();
        }

        public void ToggleSub(string id, int index)
        {
            var t = Find(id);
            if (t == null || index < 0 || index >= t.Subs.Count) return;
            t.Subs[index].Done = !t.Subs[index].Done;
            if (t.Subs.Count > 0) t.Done = t.Subs.All(s => s.Done);
            Save();
        }
    }
}