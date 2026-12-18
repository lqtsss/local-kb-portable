using System;
using System.Collections.Generic;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Workbench
{
    public class DayCell
    {
        public string Key { get; set; }
        public string Day { get; set; }
        public Brush Foreground { get; set; }
        public bool IsToday { get; set; }
        public bool IsSelected { get; set; }
        public bool HasTodo { get; set; }
        public bool HasEvent { get; set; }
        public bool HasLate { get; set; }
    }

    /// <summary>滚轮平滑滚动：一格滑一段，带缓动收尾。</summary>
    class SmoothScroll
    {
        readonly ScrollViewer _sv;
        double _target;
        System.Windows.Threading.DispatcherTimer _timer;

        public SmoothScroll(ScrollViewer sv, double pixelsPerNotch = 64)
        {
            _sv = sv;
            PixelsPerNotch = pixelsPerNotch;
            _sv.PreviewMouseWheel += OnWheel;
            _sv.PanningMode = PanningMode.VerticalOnly;
            _sv.Unloaded += (_, __) => _timer?.Stop();
        }

        public double PixelsPerNotch { get; set; }

        public void Attach() { }

        void OnWheel(object sender, MouseWheelEventArgs e)
        {
            if (_sv.ScrollableHeight <= 0) return;
            e.Handled = true;
            var step = PixelsPerNotch * (e.Delta / 120.0);
            _target = Math.Max(0, Math.Min(_sv.ScrollableHeight, _target - step));
            if (_timer == null)
            {
                _timer = new System.Windows.Threading.DispatcherTimer(
                    System.Windows.Threading.DispatcherPriority.Render)
                { Interval = TimeSpan.FromMilliseconds(16) };
                _timer.Tick += Tick;
            }
            _timer.Start();
        }

        void Tick(object sender, EventArgs e)
        {
            var cur = _sv.VerticalOffset;
            var diff = _target - cur;
            if (Math.Abs(diff) < 0.6)
            {
                _sv.ScrollToVerticalOffset(_target);
                _timer.Stop();
                return;
            }
            _sv.ScrollToVerticalOffset(cur + diff * 0.32);
        }
    }
    public partial class StickyWindow : Window
    {
        readonly TodoStore _store = App.Store;
        readonly string _uiPath = Paths.UiFile;

        DateTime _viewMonth = new(DateTime.Today.Year, DateTime.Today.Month, 1);
        DateTime? _selDate;
        bool _drawerTrash;

        public StickyWindow()
        {
            InitializeComponent();
            LoadUi();
            new SmoothScroll(TodoScroll).Attach();
            new SmoothScroll(EventScroll).Attach();
            if (DrawerScroll != null) new SmoothScroll(DrawerScroll).Attach();
            RefreshAll();

            // 记住窗口位置
            if (!string.IsNullOrEmpty(_ui))
            {
                try
                {
                    var ui = JsonDocument.Parse(_ui);
                    Left = ui.RootElement.GetProperty("x").GetDouble();
                    Top = ui.RootElement.GetProperty("y").GetDouble();
                }
                catch { }
            }
            Closing += (_, __) => SaveUi();
            Loaded += (_, __) =>
            {
                BuildSwatches();
                if (HexBox != null) HexBox.Text = _bgColor;
                ApplyBackground();
                var anchor = _savedAnchor ?? new SavedPosition(string.Empty, 1, 0.45);
                var dpi = VisualTreeHelper.GetDpi(this);
                RestoreAnchor(anchor, (int)Math.Round(Width * dpi.DpiScaleX), (int)Math.Round(Height * dpi.DpiScaleY));
                StartInboxWatch();
                InitTray();
                if (Environment.GetCommandLineArgs().Any(a => a == "--tray" || a == "-m"))
                {
                    Hide();   // 开机自启：直接待在托盘里，不弹窗打扰
                }
                // 启动时把 inbox 里的存量请求执行掉（挂件没开时投递的也不会丢）
                Dispatcher.BeginInvoke(new Action(ProcessInbox), System.Windows.Threading.DispatcherPriority.Background);
                StartInboxPoll();
                StartClock();
                if (_wantCollapsed) CollapseToSidebar(null, null);
            };
        }

        string _ui;

        void LoadUi()
        {
            try
            {
                if (File.Exists(_uiPath))
                {
                    _ui = File.ReadAllText(_uiPath);
                    var doc = JsonDocument.Parse(_ui).RootElement;
                    if (doc.TryGetProperty("opacity", out var op))
                    {
                        OpacitySlider.Value = op.GetDouble();
                        Opacity = op.GetDouble() / 100.0;
                        OpacityText.Text = $"{(int)op.GetDouble()}%";
                    }
                    if (doc.TryGetProperty("bg", out var bgv)) _bgColor = bgv.GetString() ?? _bgColor;
                    if (doc.TryGetProperty("bgImg", out var bgi)) _bgImage = bgi.GetString() ?? "";
                    if (doc.TryGetProperty("bgDim", out var bgd) && DimSlider != null) DimSlider.Value = bgd.GetDouble();
                    if (doc.TryGetProperty("snap", out var sp) && SnapBox != null) SnapBox.IsChecked = sp.GetBoolean();
                    if (doc.TryGetProperty("topmost", out var tp) && tp.GetBoolean())
                    {
                        TopmostBox.IsChecked = true;
                        Topmost = true;
                    }
                    // 位置：只认「显示器名 + 比例」，不认绝对坐标，换屏/换缩放都不会跑出去
                    if (doc.TryGetProperty("mon", out var mon))
                    {
                        _savedAnchor = new SavedPosition(
                            mon.GetString() ?? "",
                            doc.TryGetProperty("px", out var pxv) ? pxv.GetDouble() : 1,
                            doc.TryGetProperty("py", out var pyv) ? pyv.GetDouble() : 0.45);
                    }
                    if (doc.TryGetProperty("tray", out var tv)) _closeToTray = tv.GetBoolean();
                    if (doc.TryGetProperty("collapsed", out var cv) && cv.GetBoolean())
                        _wantCollapsed = true;
                }
            }
            catch { }
        }

        void SaveUi()
        {
            try
            {
                var obj = new
                {
                    opacity = (int)OpacitySlider.Value,
                    topmost = TopmostBox.IsChecked == true,
                    snap = SnapBox?.IsChecked == true,
                    bg = _bgColor,
                    bgImg = _bgImage,
                    bgDim = DimSlider?.Value ?? 45,
                    collapsed = _collapsed,
                    tray = _closeToTray,
                    mon = (_collapsed ? _anchor : CurrentAnchor()).Monitor,
                    px = (_collapsed ? _anchor : CurrentAnchor()).X,
                    py = (_collapsed ? _anchor : CurrentAnchor()).Y,
                };
                File.WriteAllText(_uiPath, JsonSerializer.Serialize(obj));
            }
            catch { }
        }

        // ───────── 设置：背景颜色 / 图片 ─────────
        string _bgColor = "#181C25";
        string _bgImage = "";

        static readonly string[] Presets =
        {
            "#181C25", "#11151C", "#1F2430", "#2A2036", "#102A2A",
            "#2B1B1B", "#1A2438", "#000000"
        };

        void BuildSwatches()
        {
            if (ColorSwatches == null || ColorSwatches.Children.Count > 0) return;
            foreach (var hex in Presets)
            {
                var b = new Button
                {
                    Width = 26, Height = 26, Margin = new Thickness(0, 0, 6, 6),
                    ToolTip = hex, Tag = hex, Cursor = System.Windows.Input.Cursors.Hand,
                };
                var col = (Color)ColorConverter.ConvertFromString(hex);
                b.Template = MakeSwatchTemplate(col);
                b.Click += (s2, e2) =>
                {
                    _bgColor = (string)((Button)s2).Tag;
                    HexBox.Text = _bgColor;
                    ApplyBackground();
                    SaveUi();
                };
                ColorSwatches.Children.Add(b);
            }
        }

        static ControlTemplate MakeSwatchTemplate(Color c)
        {
            var border = new FrameworkElementFactory(typeof(Border));
            border.SetValue(Border.BackgroundProperty, new SolidColorBrush(c));
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
            border.SetValue(Border.BorderBrushProperty, new SolidColorBrush(Color.FromRgb(0x3A, 0x43, 0x56)));
            border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            var t = new ControlTemplate(typeof(Button)) { VisualTree = border };
            return t;
        }

        void SetPanels(byte alpha)
        {
            var b = new SolidColorBrush(Color.FromArgb(alpha, 0x1C, 0x21, 0x30));
            if (CalPanel != null) CalPanel.Background = b;
            if (TodoPanel != null) TodoPanel.Background = b;
            if (EventPanel != null) EventPanel.Background = b;
        }

        void ApplyBackground()
        {
            var col = ParseColor(_bgColor, Color.FromRgb(0x18, 0x1C, 0x25));
            if (!string.IsNullOrEmpty(_bgImage) && System.IO.File.Exists(_bgImage))
            {
                BgLayer.Visibility = Visibility.Visible;
                try
                {
                    var bmp = new System.Windows.Media.Imaging.BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                    bmp.UriSource = new Uri(_bgImage);
                    bmp.EndInit();
                    BgBrush.ImageSource = bmp;
                }
                catch { BgLayer.Visibility = Visibility.Collapsed; }
                var dim = (byte)(DimSlider?.Value ?? 45);
                ExpandedView.Background = new SolidColorBrush(Color.FromArgb((byte)(dim * 2.55), col.R, col.G, col.B));
                CollapsedView.Background = ExpandedView.Background;
                SetPanels(186);   // 73% 不透明：图片透出来，字还看得清
                if (BgPathText != null) BgPathText.Text = System.IO.Path.GetFileName(_bgImage);
            }
            else
            {
                BgLayer.Visibility = Visibility.Collapsed;
                ExpandedView.Background = new SolidColorBrush(col);
                CollapsedView.Background = new SolidColorBrush(col);
                SetPanels(255);   // 不透明
                if (BgPathText != null) BgPathText.Text = "未选择";
            }
        }

        static Color ParseColor(string hex, Color fallback)
        {
            try { return (Color)ColorConverter.ConvertFromString(hex); } catch { return fallback; }
        }

        void ToggleSettings(object s, RoutedEventArgs e)
        {
            SettingsView.Visibility = SettingsView.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            if (SettingsView.Visibility == Visibility.Visible) BuildSwatches();
        }

        void ApplyHex(object s, RoutedEventArgs e)
        {
            var hex = (HexBox.Text ?? "").Trim();
            if (!hex.StartsWith("#")) hex = "#" + hex;
            if (hex.Length != 7) { MessageBox.Show("颜色格式： #RRGGBB", "提示"); return; }
            _bgColor = hex;
            ApplyBackground();
            SaveUi();
        }

        void PickBgImage(object s, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择背景图片",
                Filter = "图片|*.png;*.jpg;*.jpeg;*.bmp;*.webp|所有文件|*.*",
            };
            if (dlg.ShowDialog() == true)
            {
                _bgImage = dlg.FileName;
                ApplyBackground();
                SaveUi();
            }
        }

        void ClearBgImage(object s, RoutedEventArgs e)
        {
            _bgImage = "";
            ApplyBackground();
            SaveUi();
        }

        void DimChanged(object s, RoutedPropertyChangedEventArgs<double> e)
        {
            if (DimText == null) return;
            DimText.Text = $"{(int)e.NewValue}%";
            if (!string.IsNullOrEmpty(_bgImage)) ApplyBackground();
        }
        // ───────── 多屏 / DPI 正确的工作区 ─────────
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO info);

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct RECT { public int Left, Top, Right, Bottom; }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct MONITORINFO { public int cbSize; public RECT rcMonitor; public RECT rcWork; public uint dwFlags; }

        /// <summary>当前窗口所在屏幕的工作区，单位是 WPF 逻辑像素。</summary>
        Rect WorkArea()
        {
            try
            {
                var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                var mon = MonitorFromWindow(hwnd, 2 /*MONITOR_DEFAULTTONEAREST*/);
                if (mon != IntPtr.Zero)
                {
                    var mi = new MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFO>() };
                    if (GetMonitorInfo(mon, ref mi))
                    {
                        var dpi = VisualTreeHelper.GetDpi(this);
                        return new Rect(
                            mi.rcWork.Left / dpi.DpiScaleX,
                            mi.rcWork.Top / dpi.DpiScaleY,
                            (mi.rcWork.Right - mi.rcWork.Left) / dpi.DpiScaleX,
                            (mi.rcWork.Bottom - mi.rcWork.Top) / dpi.DpiScaleY);
                    }
                }
            }
            catch { }
            return SystemParameters.WorkArea;
        }
        // ───────── 贴边吸附 / 自动收起（学挂件） ─────────
        System.Windows.Threading.DispatcherTimer _hideTimer;

        bool SnapEnabled => SnapBox == null || SnapBox.IsChecked == true;

        bool DockedToEdge()
        {
            var wa = WorkArea();
            return Math.Abs(Left - wa.Left) < 2 || Math.Abs(wa.Right - (Left + Width)) < 2;
        }

        public static void Dbg(string msg)
        {
            try
            {
                var p = System.IO.Path.Combine(Paths.DataDir, "debug.log");
                System.IO.File.AppendAllText(p, DateTime.Now.ToString("HH:mm:ss.fff") + "  " + msg + "\r\n");
            }
            catch { }
        }

        IntPtr Hwnd() => new System.Windows.Interop.WindowInteropHelper(this).Handle;

        /// <summary>照 windowPlacement.Snap：先夹进工作区，再按阈值贴边（物理像素）。</summary>
        void SnapToEdges()
        {
            if (!SnapEnabled) return;
            var hwnd = Hwnd();
            if (hwnd == IntPtr.Zero) return;
            var screen = Screens.Current(hwnd);
            var bounds = Win.Bounds(hwnd);
            var threshold = (int)Math.Round(16 * VisualTreeHelper.GetDpi(this).DpiScaleX);
            var p = WindowPlacement.Snap(screen.Work, bounds, threshold);
            Dbg("snap from " + bounds.X + "," + bounds.Y + " to " + p.X + "," + p.Y);
            Win.Move(hwnd, p);
        }

        /// <summary>存「显示器名 + 比例」，不存绝对坐标。</summary>
        SavedPosition CurrentAnchor()
        {
            var hwnd = Hwnd();
            if (hwnd == IntPtr.Zero) return new SavedPosition(string.Empty, 1, 0);
            var screen = Screens.Current(hwnd);
            return WindowPlacement.Capture(screen.DeviceName, screen.Work, Win.Bounds(hwnd));
        }

        /// <summary>按锚点还原（先回到那块屏，再按比例摆）。</summary>
        void RestoreAnchor(SavedPosition saved, int width, int height)
        {
            var hwnd = Hwnd();
            if (hwnd == IntPtr.Zero || saved == null) return;
            var screen = Screens.ByName(saved.Monitor);
            Win.Move(hwnd, new PixelPoint(screen.Work.X + 8, screen.Work.Y + 8));
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    var p = WindowPlacement.Restore(screen.Work, width, height, saved);
                    Win.Move(hwnd, p);
                }
                catch { }
            }), System.Windows.Threading.DispatcherPriority.ContextIdle);
        }

        void ArmAutoHide()
        {
            if (!SnapEnabled || _collapsed || !DockedToEdge()) { StopAutoHide(); return; }
            _hideTimer ??= new System.Windows.Threading.DispatcherTimer
            { Interval = TimeSpan.FromMilliseconds(1100) };
            _hideTimer.Tick -= HideTick;
            _hideTimer.Tick += HideTick;
            _hideTimer.Stop();
            _hideTimer.Start();
        }

        void HideTick(object sender, EventArgs e)
        {
            _hideTimer.Stop();
            if (!SnapEnabled || _collapsed) return;
            if (!IsMouseOver) CollapseToSidebar(null, null);
        }

        void StopAutoHide() => _hideTimer?.Stop();

        void OnWindowMouseMove(object sender, MouseEventArgs e)
        {
            if (_dragging) { DragMoveStep(); return; }
            if (_collapsed)
            {
                StopAutoHide();
                ExpandFromSidebar(null, null);
            }
        }

        void OnWindowMouseLeave(object sender, MouseEventArgs e) => ArmAutoHide();
        void OnWindowMouseEnter(object sender, MouseEventArgs e) => StopAutoHide();

        void OnSlimMouseEnter(object sender, MouseEventArgs e)
        {
            StopAutoHide();
            ExpandFromSidebar(null, null);
        }

        void ClampToWorkArea()
        {
            var wa = WorkArea();
            if (Left < wa.Left + 1) Left = wa.Left;
            if (Top < wa.Top + 1) Top = wa.Top;
            if (Left + Width > wa.Right - 1) Left = wa.Right - Width;
            if (Top + Height > wa.Bottom - 1) Top = wa.Bottom - Height;
        }

        void ToggleSnap(object sender, RoutedEventArgs e)
        {
            if (!SnapEnabled) StopAutoHide();
            SaveUi();
        }
        // ───────── 收到侧边 ─────────
        bool _collapsed;
        double _w = 650, _h = 700, _lx, _ly;

        void CollapseToSidebar(object s, RoutedEventArgs e)
        {
            if (_collapsed) return;
            _w = Width; _h = Height; _lx = Left; _ly = Top;
            _collapsed = true;
            ExpandedView.Visibility = Visibility.Collapsed;
            CollapsedView.Visibility = Visibility.Visible;
            UpdateSlim();
            // 先记锚点（展开尺寸下的比例），再切成细条
            _anchor = CurrentAnchor();
            Width = 52; Height = 300;
            var hwnd = Hwnd();
            if (hwnd != IntPtr.Zero)
            {
                var screen = Screens.Current(hwnd);
                var right = _anchor.X >= 0.5;
                var bounds = Win.Bounds(hwnd);
                var x = right ? screen.Work.X + screen.Work.Width - bounds.Width
                              : screen.Work.X;
                var y = Math.Clamp(bounds.Y, screen.Work.Y, screen.Work.Y + Math.Max(0, screen.Work.Height - bounds.Height));
                Win.Move(hwnd, new PixelPoint(x, y));
            }
            SaveUi();
        }

        void ExpandFromSidebar(object s, RoutedEventArgs e)
        {
            if (!_collapsed) return;
            _collapsed = false;
            ExpandedView.Visibility = Visibility.Visible;
            CollapsedView.Visibility = Visibility.Collapsed;
            Width = _w; Height = _h;
            if (_anchor != null) RestoreAnchor(_anchor, (int)Math.Round(_w * VisualTreeHelper.GetDpi(this).DpiScaleX), (int)Math.Round(_h * VisualTreeHelper.GetDpi(this).DpiScaleY));
            SaveUi();
        }

        void UpdateSlim()
        {
            if (SlimText == null) return;
            var todo = _store.Tasks.Count(t => !t.IsEvent && !t.Done);
            var ev = _store.Tasks.Count(t => t.IsEvent);
            SlimText.Text = $"待办 {todo} · 日程 {ev}";
        }
        // ───────── 渲染 ─────────
        double _todoOff, _eventOff;
        SavedPosition _anchor;
        bool _wantCollapsed;
        SavedPosition _savedAnchor;

        void RefreshAll(bool resetScroll = false)
        {
            DateText.Text = DateTime.Now.ToString("M月d日 dddd");
            BuildCalendar();
            RefreshLists(resetScroll);
        }

        void BuildCalendar()
        {
            MonthText.Text = $"{_viewMonth:yyyy年M月}";
            var first = _viewMonth;
            int offset = ((int)first.DayOfWeek + 6) % 7;          // 周一开头
            var start = first.AddDays(-offset);
            var today = DateTime.Today;

            var counts = new Dictionary<string, DayFlag>();
            foreach (var t in _store.Tasks)
            {
                if (t.Done) continue;
                var d = t.WhenDate;
                if (!d.HasValue) continue;
                var k = d.Value.ToString("yyyy-MM-dd");
                if (!counts.TryGetValue(k, out var cur)) { cur = new DayFlag(); counts[k] = cur; }
                if (t.IsEvent) cur.Ev = true;
                else if (t.IsLate) cur.Late = true;
                else cur.Todo = true;
            }

            var cells = new List<DayCell>(42);
            for (int i = 0; i < 42; i++)
            {
                var d = start.AddDays(i);
                var k = d.ToString("yyyy-MM-dd");
                var c = counts.TryGetValue(k, out var cc) ? cc : new DayFlag();
                cells.Add(new DayCell
                {
                    Key = k,
                    Day = d.Day.ToString(),
                    Foreground = d.Month != _viewMonth.Month
                        ? new SolidColorBrush(Color.FromRgb(0x3F, 0x47, 0x57))
                        : new SolidColorBrush(Color.FromRgb(0xC4, 0xCC, 0xDA)),
                    IsToday = d.Date == today,
                    IsSelected = _selDate.HasValue && _selDate.Value.Date == d.Date,
                    HasTodo = c.Todo,
                    HasEvent = c.Ev,
                    HasLate = c.Late,
                });
            }
            CalGrid.ItemsSource = cells;
        }

        class DayFlag
        {
            public bool Todo;
            public bool Ev;
            public bool Late;
        }

        void RefreshLists(bool resetScroll = false)
        {
            if (!resetScroll)
            {
                _todoOff = TodoScroll.VerticalOffset;
                _eventOff = EventScroll.VerticalOffset;
            }

            bool InSel(TaskItem t)
            {
                if (!_selDate.HasValue) return true;
                var d = t.WhenDate;
                return d.HasValue && d.Value.Date == _selDate.Value.Date;
            }

            var todo = _store.Tasks.Where(t => !t.IsEvent && !t.Done && InSel(t))
                .OrderBy(t => t.WhenDate ?? DateTime.MaxValue).ToList();
            var evs = _store.Tasks.Where(t => t.IsEvent && InSel(t))
                .OrderBy(t => t.WhenDate ?? DateTime.MaxValue).ToList();

            TodoList.ItemsSource = todo;
            EventList.ItemsSource = evs;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (resetScroll) { TodoScroll.ScrollToTop(); EventScroll.ScrollToTop(); }
                else { TodoScroll.ScrollToVerticalOffset(_todoOff); EventScroll.ScrollToVerticalOffset(_eventOff); }
            }), System.Windows.Threading.DispatcherPriority.Background);
            TodoCount.Text = todo.Count.ToString();
            EventCount.Text = evs.Count.ToString();
            UpdateSlim();

            if (Drawer.Visibility == Visibility.Visible) RefreshDrawer();
        }

        void RefreshDrawer()
        {
            if (_drawerTrash)
            {
                DrawerList.ItemTemplate = (DataTemplate)FindResource("TrashTemplate");
                DrawerList.ItemsSource = _store.Trash.ToList();
            }
            else
            {
                var done = _store.Tasks.Where(t => t.Done).ToList();
                DrawerList.ItemTemplate = (DataTemplate)FindResource("TaskTemplate");
                DrawerList.ItemsSource = done;
            }
            DoneTab.Foreground = _drawerTrash ? (Brush)FindResource("Muted") : (Brush)FindResource("Brand");
            TrashTab.Foreground = _drawerTrash ? (Brush)FindResource("Brand") : (Brush)FindResource("Muted");
        }

        // ───────── 交互 ─────────

        // ───────── 投递箱：AI 写 data\inbox.json，软件执行 ─────────
        FileSystemWatcher _inboxWatch;
        readonly object _inboxLock = new();
        DateTime _inboxLastRun = DateTime.MinValue;



        // ───────── 开机自启 / 托盘（统一由主程序 SystemIntegration + 全局托盘接管） ─────────
        bool _reallyExit;          // 兼容保留：托盘「退出」时为 true
        bool _closeToTray = true;

        // ───────── 托盘（全局托盘由 App 创建，这里只初始化自启开关与「关闭收进托盘」行为） ─────────
        void InitTray()
        {
            try
            {
                AutoStartBox.IsChecked = SystemIntegration.IsAutoStartEnabled();
                CloseToTrayBox.IsChecked = _closeToTray;

                // 已开启自启时每次启动顺手刷新路径，防止用户挪了文件夹导致自启失效
                if (AutoStartBox.IsChecked == true && !SystemIntegration.AutoStartMatchesCurrentExe())
                    SystemIntegration.TrySetAutoStart(true, out _);

                Closing += OnClosingToTray;
                Dbg("tray logic ready, autostart=" + SystemIntegration.IsAutoStartEnabled());
            }
            catch (Exception ex) { Dbg("tray init fail " + ex.Message); }
        }

        public bool AllowClose { get; set; }

        void OnClosingToTray(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (_reallyExit || AllowClose || !_closeToTray) return;
            e.Cancel = true;
            SaveUi();
            Hide();                 // 收到托盘；可从托盘菜单「显示待办悬浮窗」恢复
        }

        void HideToTrayOrShow()
        {
            if (IsVisible) { SaveUi(); Hide(); }
            else { Show(); Activate(); }
        }

        void OnTrayDoubleClick(object sender, RoutedEventArgs e) => HideToTrayOrShow();

        void OnTrayToggle(object sender, RoutedEventArgs e) => HideToTrayOrShow();

        void OnTrayExit(object sender, RoutedEventArgs e)
        {
            _reallyExit = true;
            try { SaveUi(); } catch { }
            App.ExitApp();
        }

        void OnAutoStartChanged(object sender, RoutedEventArgs e)
        {
            if (AutoStartBox == null) return;
            bool on = AutoStartBox.IsChecked == true;
            if (!SystemIntegration.TrySetAutoStart(on, out var err))
            {
                AutoStartBox.IsChecked = !on;
                Dbg("autostart fail " + err);
            }
            SaveUi();
        }

        void OnCloseToTrayChanged(object sender, RoutedEventArgs e)
        {
            _closeToTray = CloseToTrayBox?.IsChecked == true;
            SaveUi();
        }

        // ───────── 时钟：让「剩余时间 / 逾期红点」真的会流动 ─────────
        System.Windows.Threading.DispatcherTimer _clock;
        DateTime _lastTickDay = DateTime.Today;

        void StartClock()
        {
            _clock = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(30)
            };
            _clock.Tick += (_, __) =>
            {
                if (IsVisible == false) return;
                try
                {
                    RefreshAll(false);      // 内部会保留两个列表的滚动位置
                    // 跨天时日历的「今天」高亮也要跟着走
                    if (DateTime.Today != _lastTickDay) { _lastTickDay = DateTime.Today; RefreshAll(false); }
                }
                catch { }
            };
            _clock.Start();
        }

        void StartInboxWatch()
        {
            try
            {
                var dir = System.IO.Path.GetDirectoryName(_store.FilePath);
                if (string.IsNullOrEmpty(dir)) return;
                Inbox.EnsureDocs(dir);
                var inboxPath = System.IO.Path.Combine(dir, "inbox.json");

                _inboxWatch = new FileSystemWatcher(dir, "inbox.json")
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                    EnableRaisingEvents = true,
                };
                _inboxWatch.Changed += (_, __) => Dispatcher.BeginInvoke(new Action(ProcessInbox));
                _inboxWatch.Created += (_, __) => Dispatcher.BeginInvoke(new Action(ProcessInbox));
                _inboxWatch.Renamed += (_, __) => Dispatcher.BeginInvoke(new Action(ProcessInbox));
                Dbg("inbox watch on " + inboxPath);
            }
            catch (Exception ex) { Dbg("inbox watch fail " + ex.Message); }
        }


        // 兜底：文件事件会漏（重命名/网络盘/编辑器保存方式各异），每 2 秒扫一次
        System.Windows.Threading.DispatcherTimer _inboxPoll;

        void StartInboxPoll()
        {
            _inboxPoll = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _inboxPoll.Tick += (_, __) => ProcessInbox();
            _inboxPoll.Start();
        }

        void ProcessInbox()
        {
            lock (_inboxLock)
            {
                if ((DateTime.Now - _inboxLastRun).TotalMilliseconds < 150) return;
                _inboxLastRun = DateTime.Now;

                var dir = System.IO.Path.GetDirectoryName(_store.FilePath);
                var inboxPath = System.IO.Path.Combine(dir, "inbox.json");
                var resultPath = System.IO.Path.Combine(dir, "inbox.result.json");
                var logPath = System.IO.Path.Combine(dir, "api.log");

                // ── 先认领：把 inbox.json 原子改名成 inbox.claim，再执行 ──
                // 这样执行期间的任何新写入都落在新建的空 inbox.json 上，不会被 `[]` 擦掉
                var claimPath = System.IO.Path.Combine(dir, "inbox.claim");
                try
                {
                    if (File.Exists(claimPath)) File.Delete(claimPath);
                    if (!File.Exists(inboxPath)) return;
                    // 空队列直接跳过，不用认领
                    var peek = File.ReadAllText(inboxPath).Trim();
                    if (peek.Length == 0 || peek == "[]") return;
                    File.Move(inboxPath, claimPath);
                }
                catch (Exception ex) { Dbg("inbox claim fail " + ex.Message); return; }

                // 立刻补一个空投递箱，AI 马上就能继续写
                try { File.WriteAllText(inboxPath, "[]"); } catch { }

                JsonArray ops;
                try { ops = Inbox.TryRead(claimPath); }
                catch (Exception ex) { Dbg("inbox read fail " + ex.Message); ops = null; }

                if (ops == null)
                {
                    // 解析不出来：保留证据，别把内容吞掉
                    try
                    {
                        var bad = System.IO.Path.Combine(dir,
                            "inbox.bad-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".json");
                        File.Move(claimPath, bad);
                        Dbg("inbox bad -> " + System.IO.Path.GetFileName(bad));
                    }
                    catch { }
                    return;
                }

                JsonObject result;
                try { result = Inbox.Apply(_store, ops); }
                catch (Exception ex)
                {
                    result = new JsonObject { ["ok"] = 0, ["fail"] = ops.Count, ["error"] = ex.Message };
                }

                try
                {
                    Inbox.WriteJson(resultPath, result);
                    try { File.Delete(claimPath); } catch { }
                    File.AppendAllText(logPath,
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  in=" + ops.ToJsonString() +
                        "  out=" + result.ToJsonString() + Environment.NewLine);
                }
                catch (Exception ex) { Dbg("inbox write fail " + ex.Message); }

                _store.Load();
                RefreshAll(false);
                Dbg("inbox applied ok=" + result["ok"] + " fail=" + result["fail"]);
            }
        }

        // ───────── 拖动：自己接管，拖动过程中就不许出屏 ─────────
        bool _dragging;
        PixelPoint _grabCursor;
        PixelRect _grabBounds;

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct POINT { public int X, Y; }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool GetCursorPos(out POINT p);

        static PixelPoint CursorPos()
        {
            GetCursorPos(out var p);
            return new PixelPoint(p.X, p.Y);
        }

        void OpenFiles(object sender, MouseButtonEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.DataContext is TaskItem t && t.Files.Count > 0)
            {
                foreach (var f in t.Files)
                {
                    try
                    {
                        if (!System.IO.File.Exists(f.Path)) { MessageBox.Show("文件不存在：" + f.Path, "待办 · 日程"); continue; }
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(f.Path) { UseShellExecute = true });
                        break;   // 打开第一个就够，避免一次弹一堆
                    }
                    catch (Exception ex) { MessageBox.Show("打不开：" + ex.Message, "待办 · 日程"); }
                }
                e.Handled = true;
            }
        }

        void OnDragArea(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;
            if (_collapsed) return;   // 收起时不拖（点哪都展开）
            var src = e.OriginalSource as DependencyObject;
            while (src != null)
            {
                if (src is Button || src is TextBox || src is CheckBox || src is Slider) return;
                src = System.Windows.Media.VisualTreeHelper.GetParent(src);
            }
            var hwnd = Hwnd();
            if (hwnd == IntPtr.Zero) return;
            _dragging = true;
            _grabCursor = CursorPos();
            _grabBounds = Win.Bounds(hwnd);
            Dbg("drag-start " + _grabBounds.X + "," + _grabBounds.Y + " cursor " + _grabCursor.X + "," + _grabCursor.Y);
            try { CaptureMouse(); } catch { }
            e.Handled = true;
        }

        void DragMoveStep()
        {
            if (!_dragging) return;
            var hwnd = Hwnd();
            if (hwnd == IntPtr.Zero) return;
            var cur = CursorPos();
            var dx = cur.X - _grabCursor.X;
            var dy = cur.Y - _grabCursor.Y;
            var screen = Screens.Current(hwnd);
            var wa = screen.Work;
            var x = _grabBounds.X + dx;
            var y = _grabBounds.Y + dy;
            // 拖动过程中就夹在屏幕内 —— 不会出现“跑到屏外再弹回”
            x = Math.Clamp(x, wa.X, wa.X + Math.Max(0, wa.Width - _grabBounds.Width));
            y = Math.Clamp(y, wa.Y, wa.Y + Math.Max(0, wa.Height - _grabBounds.Height));
            Win.Move(hwnd, new PixelPoint(x, y));
        }

        void EndDrag()
        {
            if (!_dragging) return;
            _dragging = false;
            try { ReleaseMouseCapture(); } catch { }
            SnapToEdges();
            SaveUi();
            ArmAutoHide();
            Dbg("drag-end " + Win.Bounds(Hwnd()).X + "," + Win.Bounds(Hwnd()).Y);
        }

        void OnDragEndEvent(object sender, MouseButtonEventArgs e)
        {
            if (_dragging) EndDrag();
        }

        // ───────── 交互 ─────────

        void PrevMonth(object s, RoutedEventArgs e) { _viewMonth = _viewMonth.AddMonths(-1); RefreshAll(true); }
        void NextMonth(object s, RoutedEventArgs e) { _viewMonth = _viewMonth.AddMonths(1); RefreshAll(true); }

        void ShowAll(object s, RoutedEventArgs e)
        {
            _selDate = null;
            RefreshAll();
        }

        void ToggleExpand(object s, RoutedEventArgs e)
        {
            if (s is Button b && b.Tag is string id)
            {
                var t = _store.Find(id);
                if (t != null) { t.IsExpanded = !t.IsExpanded; RefreshLists(); }
            }
        }

        void GoToday(object s, RoutedEventArgs e)
        {
            var n = DateTime.Today;
            _viewMonth = new DateTime(n.Year, n.Month, 1);
            _selDate = n;
            RefreshAll(true);
        }

        void PickDay(object s, RoutedEventArgs e)
        {
            if (s is Button b && b.Tag is string key && DateTime.TryParse(key, out var d))
            {
                _selDate = _selDate.HasValue && _selDate.Value.Date == d.Date ? null : d;
                RefreshAll(true);
            }
        }

        void ToggleDone(object s, RoutedEventArgs e)
        {
            if (s is Button b && b.Tag is string id) { _store.ToggleDone(id); RefreshAll(); }
        }

        void ToggleSub(object s, RoutedEventArgs e)
        {
            // 找到所属任务
            if (s is Button b && b.Tag is SubItem sub)
            {
                foreach (var t in _store.Tasks)
                {
                    var idx = t.Subs.IndexOf(sub);
                    if (idx >= 0) { _store.ToggleSub(t.Id, idx); RefreshAll(); return; }
                }
            }
        }

        void NewTask(object s, RoutedEventArgs e)
        {
            var w = new TaskEditWindow(null) { Owner = this };
            if (w.ShowDialog() == true && w.Result != null)
            {
                if (_selDate.HasValue && string.IsNullOrEmpty(w.Result.Due))
                    w.Result.Due = _selDate.Value.ToString("yyyy-MM-dd") + "T18:00:00";
                _store.Add(w.Result);
                RefreshAll();
            }
        }

        void EditTask(object s, RoutedEventArgs e)
        {
            if (s is Button b && b.Tag is string id)
            {
                var t = _store.Find(id);
                if (t == null) return;
                var w = new TaskEditWindow(t) { Owner = this };
                if (w.ShowDialog() == true) { _store.Update(t); RefreshAll(); }
            }
        }

        void DeleteTask(object s, RoutedEventArgs e)
        {
            if (s is Button b && b.Tag is string id)
            {
                if (MessageBox.Show("放进回收站？", "删除", MessageBoxButton.OKCancel) == MessageBoxResult.OK)
                {
                    _store.Delete(id);
                    RefreshAll();
                }
            }
        }

        void RestoreTask(object s, RoutedEventArgs e)
        {
            if (s is Button b && b.Tag is string id) { _store.Restore(id); RefreshAll(); }
        }

        void PurgeTask(object s, RoutedEventArgs e)
        {
            if (s is Button b && b.Tag is string id)
            {
                if (MessageBox.Show("彻底删除，无法恢复？", "确认", MessageBoxButton.OKCancel) == MessageBoxResult.OK)
                {
                    _store.Purge(id);
                    RefreshAll();
                }
            }
        }

        void ToggleDrawer(object s, RoutedEventArgs e)
        {
            Drawer.Visibility = Drawer.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            if (Drawer.Visibility == Visibility.Visible) RefreshDrawer();
        }

        void ShowDone(object s, RoutedEventArgs e) { _drawerTrash = false; RefreshDrawer(); }
        void ShowTrash(object s, RoutedEventArgs e) { _drawerTrash = true; RefreshDrawer(); }

        void OpacityChanged(object s, RoutedPropertyChangedEventArgs<double> e)
        {
            if (OpacityText == null) return;
            OpacityText.Text = $"{(int)e.NewValue}%";
            Opacity = e.NewValue / 100.0;
        }

        void ToggleTopmost(object s, RoutedEventArgs e)
        {
            Topmost = TopmostBox.IsChecked == true;
        }

        void CollapseWindow(object s, RoutedEventArgs e)
        {
            WindowState = WindowState == WindowState.Minimized ? WindowState.Normal : WindowState.Minimized;
        }

        void CloseWindow(object s, RoutedEventArgs e) => Close();
    }
}
