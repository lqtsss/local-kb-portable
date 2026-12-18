using System;
using System.IO;

namespace Workbench
{
    /// <summary>工作台根目录与常用路径（全部数据都在根目录下，拷走整个文件夹即迁移）。</summary>
    public static class Paths
    {
        public static string Root { get; } = FindRoot();

        public static string DataDir => Path.Combine(Root, "data");
        public static string IndexDir => Path.Combine(Root, "index");
        public static string ModelsDir => Path.Combine(Root, "models");
        public static string TodosFile => Path.Combine(DataDir, "todos.json");
        /// <summary>悬浮窗（便签）自己的界面状态，沿用 C# 待办软件的 ui.json 格式。</summary>
        public static string UiFile => Path.Combine(DataDir, "ui.json");
        public static string NativeConfigFile => Path.Combine(DataDir, "native.json");
        public static string KbDbFile => Path.Combine(DataDir, "kb.sqlite");
        public static string ModelsConfigFile => Path.Combine(DataDir, "models.json");

        static string FindRoot()
        {
            var env = Environment.GetEnvironmentVariable("WB_ROOT");
            if (!string.IsNullOrWhiteSpace(env) && Directory.Exists(env)) return env.TrimEnd('\\', '/');

            var here = AppContext.BaseDirectory.TrimEnd('\\', '/');

            // 便携版：exe 旁边已经有一份数据（data\native.json 或 data\kb.sqlite 或 models 目录）
            if (IsRoot(here)) return here;

            // 开发 / 工作台目录：从 exe 所在目录往上找
            var d = new DirectoryInfo(AppContext.BaseDirectory);
            for (int i = 0; i < 8 && d != null; i++, d = d.Parent)
            {
                if (IsRoot(d.FullName)) return d.FullName;
            }
            return here;
        }

        static bool IsRoot(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return false;
            var data = Path.Combine(dir, "data");
            if (!Directory.Exists(data)) return false;
            if (File.Exists(Path.Combine(data, "native.json"))) return true;
            if (File.Exists(Path.Combine(data, "kb.sqlite"))) return true;
            if (File.Exists(Path.Combine(data, "todos.json"))) return true;
            if (Directory.Exists(Path.Combine(dir, "models"))) return true;
            return false;
        }
    }
}
