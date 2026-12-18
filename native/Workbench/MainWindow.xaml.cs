using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Workbench.Views;

namespace Workbench
{
    /// <summary>所有页面的小基类：切到该页时调用 RefreshAsync 重新拉数据。</summary>
    public class PageBase : UserControl
    {
        public virtual Task RefreshAsync() => Task.CompletedTask;
        public virtual void OnActivated() { }
    }

    public partial class MainWindow : Window
    {
        readonly Dictionary<string, PageBase> _pages = new();
        readonly Dictionary<string, string> _titles = new()
        {
            ["overview"] = "概览",
            ["todos"] = "待办 · 日程",
            ["files"] = "文件",
            ["search"] = "检索台",
            ["settings"] = "设置",
        };
        PageBase _current;
        string _currentKey = "";
        public static StatusDto LastStatus { get; private set; }
        public bool BackendReady { get; private set; }

        public MainWindow()
        {
            InitializeComponent();
            FitToWorkArea();
            Loaded += OnLoaded;
        }

        /// <summary>按当前显示器可用区域收敛窗口尺寸，避免小屏 / 高缩放下窗口超出屏幕导致右侧与底部控件点不到。</summary>
        void FitToWorkArea()
        {
            var wa = SystemParameters.WorkArea;
            double maxW = Math.Max(720, wa.Width - 12);
            double maxH = Math.Max(460, wa.Height - 12);
            MinWidth = Math.Min(880, maxW);
            MinHeight = Math.Min(560, maxH);
            Width = Math.Min(1240, maxW);
            Height = Math.Min(820, maxH);
            // 最大化时也不要超出可用区域
            MaxWidth = Math.Max(MinWidth, wa.Width);
            MaxHeight = Math.Max(MinHeight, wa.Height);
        }

        public PageBase GetPage(string key)
        {
            if (_pages.TryGetValue(key, out var p)) return p;
            switch (key)
            {
                case "overview": p = new OverviewPage(); break;
                case "todos": p = new TodoPage(); break;
                case "files": p = new FilesPage(); break;
                case "search": p = new SearchPage(); break;
                case "settings": p = new SettingsPage(); break;
                default: p = new OverviewPage(); break;
            }
            _pages[key] = p;
            return p;
        }

        async void OnLoaded(object sender, RoutedEventArgs e)
        {
            ShowPage("overview");
            FootSvc.Text = "知识库：初始化中…";
            var ok = await Api.InitAsync();
            BackendReady = ok;
            if (!ok)
            {
                FootSvc.Text = "知识库：初始化失败";
                FootSvc.ToolTip = LocalKb.Instance.LastError;
                if (_current is OverviewPage op) await op.RefreshAsync();
                return;
            }
            await RefreshStatusAsync();
            if (_current != null) await _current.RefreshAsync();
        }

        public async Task RefreshStatusAsync()
        {
            try { ApplyStatus(await Api.StatusAsync()); }
            catch (Exception ex)
            {
                FootSvc.Text = "服务：未就绪";
                FootSvc.ToolTip = ex.Message;
            }
        }

        /// <summary>把内置知识库的状态刷到顶栏指示灯和左下角状态。</summary>
        public void ApplyStatus(StatusDto st)
        {
            LastStatus = st;
            FootStats.Text = $"文档 {st.Stats.Docs} · 分块 {st.Stats.Chunks}";
            FootSvc.Text = st.Runtime.Online ? "知识库：内置运行 · 无需外部依赖" : "知识库：向量环境未就绪";
            RenderLights(st);
        }

        void RenderLights(StatusDto st)
        {
            Lights.Children.Clear();
            var embed = st.Providers.Find(p => p.Kind == "embedding");
            var chat = st.Providers.Find(p => p.Kind == "chat" && p.InUse);
            AddLight("内置运行", st.Runtime.Online);
            bool embedOk = embed != null && embed.Ready && st.IndexMatched;
            AddLight(embed != null && embed.Ready ? (st.EmbedDim > 0 ? $"向量 {st.EmbedDim} 维" : "仅 BM25") : "向量未就绪", embedOk);
            string chatText = chat == null ? "问答：不生成"
                : (chat.Label.StartsWith("不生成") ? "问答：不生成" : ShortLabel(chat.Label));
            AddLight(chatText, chat == null || chat.Ready);
        }

        static string ShortLabel(string s)
        {
            if (string.IsNullOrEmpty(s)) return "问答";
            return s.Length > 14 ? s.Substring(0, 14) + "…" : s;
        }

        void AddLight(string text, bool ok)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(new Ellipse
            {
                Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center,
                Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(ok ? "#4ADE80" : "#FF6B81")),
            });
            sp.Children.Add(new TextBlock
            {
                Text = text, Margin = new Thickness(5, 0, 0, 0), FontSize = 11.5,
                Foreground = (Brush)FindResource("Muted"), VerticalAlignment = VerticalAlignment.Center,
            });
            Lights.Children.Add(sp);
        }

        void OnNavChecked(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded) return;
            if (sender is RadioButton rb && rb.Tag is string key)
                ShowPage(key);
        }

        /// <summary>全局快捷键：Ctrl+1~5 切页、Ctrl+F / Ctrl+K 聚焦检索框、Ctrl+N 新建待办、F5 刷新当前页。</summary>
        void OnWindowKeyDown(object sender, KeyEventArgs e)
        {
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            var mods = Keyboard.Modifiers;
            if (mods == ModifierKeys.Control)
            {
                switch (key)
                {
                    case Key.D1: case Key.NumPad1: ShowPage("overview"); e.Handled = true; return;
                    case Key.D2: case Key.NumPad2: ShowPage("todos"); e.Handled = true; return;
                    case Key.D3: case Key.NumPad3: ShowPage("files"); e.Handled = true; return;
                    case Key.D4: case Key.NumPad4: ShowPage("search"); e.Handled = true; return;
                    case Key.D5: case Key.NumPad5: ShowPage("settings"); e.Handled = true; return;
                    case Key.F:
                    case Key.K:
                        ShowPage("search");
                        // 等页面切过去并加载完再聚焦，避免刚设置 Content 时焦点吃不进去
                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            if (GetPage("search") is SearchPage sp) sp.FocusQuery();
                        }), System.Windows.Threading.DispatcherPriority.Input);
                        e.Handled = true;
                        return;
                    case Key.N:
                        ShowPage("todos");
                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            if (GetPage("todos") is TodoPage tp) tp.OpenNewTask();
                        }), System.Windows.Threading.DispatcherPriority.Input);
                        e.Handled = true;
                        return;
                }
            }
            else if (mods == ModifierKeys.None && key == Key.F5)
            {
                _ = RefreshCurrentAsync();
                e.Handled = true;
            }
        }

        public async void ShowPage(string key)
        {
            if (!_titles.ContainsKey(key)) return;
            _currentKey = key;
            var page = GetPage(key);
            _current = page;
            PageHost.Content = page;
            PageTitle.Text = _titles[key];
            page.OnActivated();
            // 同步侧栏选中态（程序内跳转时）
            foreach (var child in FindNavButtons(this))
                if ((child.Tag as string) == key && child.IsChecked != true) child.IsChecked = true;
            try { await page.RefreshAsync(); } catch { }
        }

        static IEnumerable<RadioButton> FindNavButtons(DependencyObject root)
        {
            if (root is RadioButton rb) yield return rb;
            int n = 0;
            try { n = VisualTreeHelper.GetChildrenCount(root); } catch { }
            for (int i = 0; i < n; i++)
                foreach (var x in FindNavButtons(VisualTreeHelper.GetChild(root, i))) yield return x;
        }

        void OnRefreshClick(object sender, RoutedEventArgs e)
        {
            _ = RefreshCurrentAsync();
        }

        public async Task RefreshCurrentAsync()
        {
            if (!RefreshBtn.IsEnabled) return;
            RefreshBtn.IsEnabled = false;
            var old = RefreshBtn.Content;
            RefreshBtn.Content = "⟳  刷新中…";
            try
            {
                await RefreshStatusAsync();
                if (_current != null)
                {
                    try { await _current.RefreshAsync(); } catch { }
                }
            }
            finally
            {
                RefreshBtn.Content = old;
                RefreshBtn.IsEnabled = true;
            }
        }

        /// <summary>真正退出时置 true 放行关闭；普通点 ✕ 只是收进托盘。</summary>
        public bool AllowClose { get; set; }

        /// <summary>从托盘恢复并前置主窗口。</summary>
        public void ShowFromTray()
        {
            if (!IsVisible) Show();
            ShowInTaskbar = true;
            Opacity = 1;
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            // 临时置顶再取消：绕过 Windows 前台锁定，确保从托盘点出来能到最前
            try { Topmost = true; Topmost = false; } catch { }
            Focus();
        }

        void HideToTray()
        {
            Hide();
            ShowInTaskbar = false;
            App.NotifyMinimizedToTray();
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            if (!AllowClose && !App.Exiting && App.Tray != null && SystemIntegration.CloseToTrayEnabled)
            {
                e.Cancel = true;
                HideToTray();
                return;
            }
            base.OnClosing(e);
        }

        protected override void OnClosed(EventArgs e)
        {
            base.OnClosed(e);
            Application.Current.Shutdown();
        }
    }
}
