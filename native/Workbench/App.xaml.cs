using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Windows;

namespace Workbench
{
    public partial class App : Application
    {
        public static TodoStore Store { get; private set; }
        public static MainWindow MainWin { get; private set; }
        public static StickyWindow StickyWin { get; private set; }
        public static TrayIcon Tray { get; private set; }
        /// <summary>true 表示正在真正退出（托盘菜单「退出工作台」或系统关机），此时主窗口关闭不再拦截。</summary>
        public static bool Exiting { get; private set; }
        /// <summary>开机自启带 --minimized 启动时，主窗口只初始化后台、不显示，直接收进托盘。</summary>
        public static bool StartMinimized { get; private set; }
        static bool _trayHintShown;
        const string MutexName = "LocalAIWorkbench_Native_v2";
        const string ShowEventName = "LocalAIWorkbench_Native_v2_Show";
        static Mutex _mutex;
        static EventWaitHandle _showEvent;          // 已运行实例监听：二次启动时把主窗口唤到前台
        static RegisteredWaitHandle _showWait;
        static LocalApiServer _apiServer;

        /// <summary>当前对外回环端口的地址（供设置页/日志显示）；未启动时为 null。</summary>
        public static string ApiEndpoint => _apiServer != null && _apiServer.Running
            ? $"127.0.0.1:{_apiServer.Port}" : null;

        /// <summary>悬浮窗（待办便签）是否随工作台启动，存在 data/native.json：{"sticky": true}。</summary>
        public static bool StickyEnabled
        {
            get
            {
                try
                {
                    if (File.Exists(Paths.NativeConfigFile))
                    {
                        var o = JsonNode.Parse(File.ReadAllText(Paths.NativeConfigFile))?.AsObject();
                        if (o?["sticky"] is JsonValue v && v.TryGetValue<bool>(out var b)) return b;
                    }
                }
                catch { }
                return true;
            }
            set
            {
                try
                {
                    JsonObject o = new JsonObject();
                    if (File.Exists(Paths.NativeConfigFile))
                        o = JsonNode.Parse(File.ReadAllText(Paths.NativeConfigFile))?.AsObject() ?? new JsonObject();
                    o["sticky"] = value;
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

        protected override void OnStartup(StartupEventArgs e)
        {
            _mutex = new Mutex(true, MutexName, out bool isNew);
            if (!isNew)
            {
                // 已有实例（可能收在托盘里）：非 --minimized 启动时唤醒它的主窗口，自己直接退出。
                bool quiet = Array.Exists(e.Args, a => a == "--minimized" || a == "--tray");
                if (!quiet) SignalExistingInstance();
                Shutdown();
                return;
            }
            base.OnStartup(e);
            try { Directory.CreateDirectory(Paths.DataDir); } catch { }
            // 系统关机/注销时放行关闭，避免主窗口收进托盘阻止关机
            SessionEnding += (_, __) => Exiting = true;

            Store = new TodoStore(TodoStore.DefaultPath());

            StartMinimized = Array.Exists(e.Args, a => a == "--minimized" || a == "--tray");
            MainWin = new MainWindow();
            if (StartMinimized)
            {
                // 开机自启：先以不可见方式显示一帧让 Loaded 里的知识库/接口初始化照常跑起来，随后立即收进托盘
                MainWin.ShowInTaskbar = false;
                MainWin.Opacity = 0;
            }
            MainWin.Show();
            InitTray();
            InitShowSignal();
            if (StartMinimized)
            {
                if (Tray != null)
                {
                    // 等 Loaded 里的知识库/接口初始化排上队之后再收进托盘（先保持透明，避免闪一下）
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        MainWin.Opacity = 1;
                        MainWin.Hide();
                        _trayHintShown = true;
                    }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                }
                else
                {
                    // 托盘创建失败就别藏窗口，否则用户找不到界面
                    MainWin.Opacity = 1;
                    MainWin.ShowInTaskbar = true;
                }
            }

            StartLocalApi();

            bool noSticky = Array.Exists(e.Args, a => a == "--no-sticky");
            if (!noSticky && StickyEnabled)
            {
                try
                {
                    StickyWin = new StickyWindow();
                    StickyWin.Closed += (_, __) => StickyWin = null;
                    StickyWin.Show();
                }
                catch { }
            }
        }

        /// <summary>监听「再次启动」信号：双击桌面快捷方式 / exe 时若已有实例在托盘里，把主窗口唤到前台。</summary>
        void InitShowSignal()
        {
            try
            {
                _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
                _showWait = ThreadPool.RegisterWaitForSingleObject(_showEvent,
                    (_, __) => Dispatcher.BeginInvoke(new Action(ShowMainWindow)),
                    null, Timeout.Infinite, false);
            }
            catch { }
        }

        /// <summary>二次启动的新进程调用：通知已在运行的实例显示主窗口。</summary>
        static void SignalExistingInstance()
        {
            try
            {
                if (EventWaitHandle.TryOpenExisting(ShowEventName, out var ev))
                {
                    using (ev) ev.Set();
                }
            }
            catch { }
        }

        void InitTray()
        {
            try
            {
                Tray = new TrayIcon(MainWin)
                {
                    OnLeftClick = ShowMainWindow,
                    BuildMenu = BuildTrayMenu,
                };
            }
            catch (Exception ex)
            {
                Tray = null;
                try
                {
                    File.AppendAllText(Path.Combine(Paths.DataDir, "app.log"),
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  [tray] 创建托盘图标失败：" + ex.Message + Environment.NewLine);
                }
                catch { }
            }
        }

        List<TrayMenuItem> BuildTrayMenu()
        {
            var items = new List<TrayMenuItem>
            {
                TrayMenuItem.Item("打开主窗口", ShowMainWindow, isDefault: true),
                TrayMenuItem.Sep(),
                TrayMenuItem.Item(StickyVisible ? "隐藏待办悬浮窗" : "显示待办悬浮窗", () => SetSticky(!StickyVisible)),
            };
            bool auto = SystemIntegration.IsAutoStartEnabled();
            bool stale = auto && !SystemIntegration.AutoStartMatchesCurrentExe();
            items.Add(TrayMenuItem.Check(stale ? "开机自启（程序已移动，点此重新登记）" : "开机自启", auto, ToggleAutoStartFromTray));
            bool sc = SystemIntegration.ShortcutExists;
            items.Add(TrayMenuItem.Item(sc ? "重新创建桌面快捷方式" : "创建桌面快捷方式", CreateShortcutFromTray));
            items.Add(TrayMenuItem.Sep());
            items.Add(TrayMenuItem.Item("退出工作台", ExitApp));
            return items;
        }

        static void ToggleAutoStartFromTray()
        {
            bool target = !SystemIntegration.IsAutoStartEnabled() || !SystemIntegration.AutoStartMatchesCurrentExe();
            if (SystemIntegration.TrySetAutoStart(target, out var err))
                Tray?.ShowBalloon("开机自启", target ? "已开启：登录 Windows 后自动收进托盘启动" : "已关闭开机自启");
            else
                Tray?.ShowBalloon("开机自启", "设置失败：" + err, error: true);
        }

        static void CreateShortcutFromTray()
        {
            if (SystemIntegration.TryCreateDesktopShortcut(out var err))
                Tray?.ShowBalloon("桌面快捷方式", "已在桌面创建「本地 AI 工作台」快捷方式");
            else
                Tray?.ShowBalloon("桌面快捷方式", "创建失败：" + err, error: true);
        }

        /// <summary>从托盘/悬浮窗/再次启动等入口把主窗口显示到前台。</summary>
        public static void ShowMainWindow()
        {
            if (MainWin == null) return;
            MainWin.ShowFromTray();
        }

        /// <summary>主窗口「收进托盘」时调用：仅首次弹一次气泡提示。</summary>
        public static void NotifyMinimizedToTray()
        {
            if (_trayHintShown || Tray == null) return;
            _trayHintShown = true;
            Tray.ShowBalloon("本地 AI 工作台", "已收进系统托盘继续在后台运行；点击托盘图标恢复，右键可退出。");
        }

        /// <summary>真正退出应用（托盘菜单 / 悬浮窗退出）。</summary>
        public static void ExitApp()
        {
            Exiting = true;
            try { if (StickyWin != null) { StickyWin.AllowClose = true; StickyWin.Close(); } } catch { }
            try { if (MainWin != null) { MainWin.AllowClose = true; MainWin.Close(); } } catch { }
            try { Current?.Shutdown(); } catch { }
        }

        public static bool StickyVisible => StickyWin != null && StickyWin.IsVisible;

        /// <summary>开关桌面悬浮窗（便签）。</summary>
        public static void SetSticky(bool on)
        {
            StickyEnabled = on;
            if (on)
            {
                if (StickyWin == null)
                {
                    StickyWin = new StickyWindow();
                    StickyWin.Closed += (_, __) => StickyWin = null;
                    StickyWin.Show();
                }
                else
                {
                    StickyWin.Show();
                    StickyWin.Activate();
                }
            }
            else if (StickyWin != null)
            {
                StickyWin.AllowClose = true;
                StickyWin.Close();
                StickyWin = null;
            }
        }

        void StartLocalApi()
        {
            try
            {
                _apiServer = new LocalApiServer
                {
                    TodosProvider = () => SnapshotTodos(),
                    TodosApplier = ops => Dispatcher.Invoke(() => Inbox.Apply(Store, ops)),
                };
                _apiServer.Start();
            }
            catch (Exception ex)
            {
                try
                {
                    File.AppendAllText(Path.Combine(Paths.DataDir, "app.log"),
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  [api] 启动回环接口失败：" + ex.Message + Environment.NewLine);
                }
                catch { }
            }
        }

        JsonObject SnapshotTodos() => Dispatcher.Invoke(() =>
        {
            var tasks = new JsonArray();
            foreach (var t in Store.Tasks) tasks.Add(TaskToJson(t));
            var trash = new JsonArray();
            foreach (var t in Store.Trash) trash.Add(TaskToJson(t));
            return new JsonObject
            {
                ["tasks"] = tasks,
                ["trash"] = trash,
                ["count"] = Store.Tasks.Count,
                ["trash_count"] = Store.Trash.Count,
            };
        });

        static JsonObject TaskToJson(TaskItem t)
        {
            var subs = new JsonArray();
            foreach (var s in t.Subs) subs.Add(new JsonObject { ["t"] = s.T, ["done"] = s.Done });
            var files = new JsonArray();
            foreach (var f in t.Files) files.Add(new JsonObject { ["name"] = f.Name, ["path"] = f.Path });
            var o = new JsonObject
            {
                ["id"] = t.Id,
                ["title"] = t.Title,
                ["kind"] = t.Kind,
                ["due"] = t.Due ?? "",
                ["start"] = t.Start ?? "",
                ["subs"] = subs,
                ["files"] = files,
                ["done"] = t.Done,
                ["note"] = t.Note ?? "",
                ["created"] = t.Created ?? "",
            };
            if (!string.IsNullOrEmpty(t.DeletedAt)) o["deleted_at"] = t.DeletedAt;
            return o;
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try { _showWait?.Unregister(null); } catch { }
            try { _showEvent?.Dispose(); } catch { }
            try { Tray?.Dispose(); } catch { }
            try { _apiServer?.Dispose(); } catch { }
            try { LocalKb.Instance.Dispose(); } catch { }
            try { _mutex?.ReleaseMutex(); } catch { }
            try { _mutex?.Dispose(); } catch { }
            base.OnExit(e);
        }
    }
}
