using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace Workbench
{
    /// <summary>桌面集成：开机自启（HKCU Run 启动项）、桌面快捷方式、托盘关闭行为配置（data\native.json）。</summary>
    public static class SystemIntegration
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunName = "Workbench";   // 沿用旧版待办（悬浮窗）的启动项名，避免出现两条自启
        public const string ShortcutName = "本地 AI 工作台.lnk";

        /// <summary>当前正在运行的可执行文件路径（单文件发布时就是 dist\本地AI工作台.exe）。</summary>
        public static string ExePath
        {
            get
            {
                try
                {
                    var p = Environment.ProcessPath;
                    if (!string.IsNullOrEmpty(p) && p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(Path.GetFileName(p), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
                        return p;
                }
                catch { }
                try
                {
                    var m = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName;
                    if (!string.IsNullOrEmpty(m) && m.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(Path.GetFileName(m), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
                        return m;
                }
                catch { }
                return Path.Combine(AppContext.BaseDirectory, "本地AI工作台.exe");
            }
        }

        // ── 开机自启 ──

        public static string AutoStartCommand => $"\"{ExePath}\" --minimized";

        /// <summary>读取启动项里登记的完整命令行（没有则为空串）。</summary>
        public static string AutoStartCommandValue
        {
            get
            {
                try
                {
                    using var k = Registry.CurrentUser.OpenSubKey(RunKey, false);
                    return k?.GetValue(RunName) as string ?? "";
                }
                catch { return ""; }
            }
        }

        public static bool IsAutoStartEnabled()
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(RunKey, false);
                var v = k?.GetValue(RunName) as string;
                return !string.IsNullOrWhiteSpace(v);
            }
            catch { return false; }
        }

        /// <summary>开机自启是否指向当前这个 exe（exe 换过目录后原启动项会失效，需要重新打开一次开关）。</summary>
        public static bool AutoStartMatchesCurrentExe()
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(RunKey, false);
                var v = k?.GetValue(RunName) as string;
                if (string.IsNullOrWhiteSpace(v)) return false;
                return v.IndexOf(ExePath, StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }

        public static bool TrySetAutoStart(bool on, out string error)
        {
            error = null;
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(RunKey, true) ?? Registry.CurrentUser.CreateSubKey(RunKey);
                if (on) k.SetValue(RunName, AutoStartCommand, RegistryValueKind.String);
                else k.DeleteValue(RunName, false);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        // ── 桌面快捷方式 ──

        public static string DesktopShortcutPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), ShortcutName);

        public static bool ShortcutExists
        {
            get { try { return File.Exists(DesktopShortcutPath); } catch { return false; } }
        }

        /// <summary>用系统自带的 WScript.Shell 在桌面创建 .lnk，不改注册表、不需要管理员权限。</summary>
        public static bool TryCreateDesktopShortcut(out string error)
        {
            error = null;
            object shell = null, sc = null;
            try
            {
                var exe = ExePath;
                if (!File.Exists(exe)) { error = "找不到程序本体：" + exe; return false; }
                var lnk = DesktopShortcutPath;
                var t = Type.GetTypeFromProgID("WScript.Shell");
                if (t == null) { error = "系统未注册 WScript.Shell，无法创建快捷方式"; return false; }
                shell = Activator.CreateInstance(t);
                sc = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
                var scType = sc?.GetType();
                if (sc == null || scType == null) { error = "创建快捷方式对象失败"; return false; }
                scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc, new object[] { exe });
                scType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, sc, new object[] { Path.GetDirectoryName(exe) ?? "" });
                scType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, sc, new object[] { exe + ",0" });
                scType.InvokeMember("Description", BindingFlags.SetProperty, null, sc, new object[] { "本地 AI 工作台 · 知识库 / 待办 / 日程" });
                scType.InvokeMember("Arguments", BindingFlags.SetProperty, null, sc, new object[] { "" });
                scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
                return File.Exists(lnk);
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                try { if (sc != null && Marshal.IsComObject(sc)) Marshal.FinalReleaseComObject(sc); } catch { }
                try { if (shell != null && Marshal.IsComObject(shell)) Marshal.FinalReleaseComObject(shell); } catch { }
            }
        }

        // ── native.json 里的开关 ──

        public static bool CloseToTrayEnabled
        {
            get => GetNativeFlag("tray_close", true);
            set => SetNativeFlag("tray_close", value);
        }

        public static bool GetNativeFlag(string key, bool def)
        {
            try
            {
                if (File.Exists(Paths.NativeConfigFile))
                {
                    var o = JsonNode.Parse(File.ReadAllText(Paths.NativeConfigFile))?.AsObject();
                    if (o?[key] is JsonValue v && v.TryGetValue<bool>(out var b)) return b;
                }
            }
            catch { }
            return def;
        }

        public static void SetNativeFlag(string key, bool value)
        {
            try
            {
                JsonObject o = new JsonObject();
                if (File.Exists(Paths.NativeConfigFile))
                    o = JsonNode.Parse(File.ReadAllText(Paths.NativeConfigFile))?.AsObject() ?? new JsonObject();
                o[key] = value;
                Directory.CreateDirectory(Paths.DataDir);
                File.WriteAllText(Paths.NativeConfigFile, o.ToJsonString(new System.Text.Json.JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                }));
            }
            catch { }
        }
    }
}
