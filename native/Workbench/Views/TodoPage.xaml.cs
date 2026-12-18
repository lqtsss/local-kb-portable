using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Workbench.Views
{
    /// <summary>主窗口里的「待办 · 日程」页（原生 WPF），与悬浮便签共用同一个 TodoStore。</summary>
    public partial class TodoPage : PageBase
    {
        readonly TodoStore _store = App.Store;
        DateTime _viewMonth = new(DateTime.Today.Year, DateTime.Today.Month, 1);
        DateTime? _selDate;
        bool _histTrash;
        DateTime _lastTickDay = DateTime.Today;
        double _todoOff, _eventOff;

        public TodoPage()
        {
            InitializeComponent();
            new SmoothScroll(TodoScroll).Attach();
            new SmoothScroll(EventScroll).Attach();
            _store.Changed += OnStoreChanged;

            var clock = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            clock.Tick += (_, __) =>
            {
                if (!IsVisible) return;
                RefreshAll(false);
                if (DateTime.Today != _lastTickDay) { _lastTickDay = DateTime.Today; RefreshAll(false); }
            };
            clock.Start();
            RefreshAll(true);
        }

        void OnStoreChanged()
        {
            // 悬浮便签改了数据 / 投递箱来了新任务：这边跟着刷新
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try { RefreshAll(false); } catch { }
            }));
        }

        public override void OnActivated() => RefreshAll(false);

        void RefreshAll(bool resetScroll = false)
        {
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

            // 空状态提示：避免整栏空白不知道是没数据还是没加载
            TodoEmpty.Text = _selDate.HasValue ? "这一天没有待办\n点右上角「＋ 新建」添加" : "暂无待办\n点右上角「＋ 新建」或 Ctrl+N 添加";
            TodoEmpty.Visibility = todo.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            EventEmpty.Text = _selDate.HasValue ? "这一天没有日程\n点右上角「＋ 新建」添加" : "暂无日程\n点右上角「＋ 新建」或 Ctrl+N 添加";
            EventEmpty.Visibility = evs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            SumText.Text = _selDate.HasValue ? _selDate.Value.ToString("yyyy年M月d日 dddd") : "全部";
            ClearSelBtn.Visibility = _selDate.HasValue ? Visibility.Visible : Visibility.Collapsed;

            RefreshHistory();
        }

        void RefreshHistory()
        {
            var done = _store.Tasks.Where(t => t.Done).ToList();
            DoneTab.Content = $"已完成 {done.Count}";
            TrashTab.Content = $"回收站 {_store.Trash.Count}";

            var brand = (Brush)FindResource("Brand");
            var muted = (Brush)FindResource("Muted");
            DoneTab.Foreground = _histTrash ? muted : brand;
            TrashTab.Foreground = _histTrash ? brand : muted;

            if (_histTrash)
            {
                HistList.ItemTemplate = (DataTemplate)FindResource("TrashTemplate");
                HistList.ItemsSource = _store.Trash.ToList();
            }
            else
            {
                HistList.ItemTemplate = (DataTemplate)FindResource("TaskTemplate");
                HistList.ItemsSource = done;
            }

            bool histEmpty = _histTrash ? _store.Trash.Count == 0 : done.Count == 0;
            HistEmpty.Text = _histTrash ? "回收站是空的" : "还没有已完成的任务";
            HistEmpty.Visibility = histEmpty ? Visibility.Visible : Visibility.Collapsed;
        }

        // ───────── 交互 ─────────
        void PrevMonth(object s, RoutedEventArgs e) { _viewMonth = _viewMonth.AddMonths(-1); RefreshAll(true); }
        void NextMonth(object s, RoutedEventArgs e) { _viewMonth = _viewMonth.AddMonths(1); RefreshAll(true); }

        void ShowAll(object s, RoutedEventArgs e)
        {
            _selDate = null;
            RefreshAll(true);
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

        void ToggleExpand(object s, RoutedEventArgs e)
        {
            if (s is Button b && b.Tag is string id)
            {
                var t = _store.Find(id);
                if (t != null) { t.IsExpanded = !t.IsExpanded; RefreshLists(); }
            }
        }

        void ToggleDone(object s, RoutedEventArgs e)
        {
            if (s is Button b && b.Tag is string id) { _store.ToggleDone(id); RefreshAll(); }
        }

        void ToggleSub(object s, RoutedEventArgs e)
        {
            if (s is Button b && b.Tag is SubItem sub)
            {
                foreach (var t in _store.Tasks)
                {
                    var idx = t.Subs.IndexOf(sub);
                    if (idx >= 0) { _store.ToggleSub(t.Id, idx); RefreshAll(); return; }
                }
            }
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
                        break;
                    }
                    catch (Exception ex) { MessageBox.Show("打不开：" + ex.Message, "待办 · 日程"); }
                }
                e.Handled = true;
            }
        }

        /// <summary>供主窗口快捷键（Ctrl+N）调用：打开「新建任务 / 日程」对话框。</summary>
        public void OpenNewTask() => NewTask(this, null);

        void NewTask(object s, RoutedEventArgs e)
        {
            var w = new TaskEditWindow(null) { Owner = Window.GetWindow(this) };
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
                var w = new TaskEditWindow(t) { Owner = Window.GetWindow(this) };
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

        void ShowDone(object s, RoutedEventArgs e) { _histTrash = false; RefreshHistory(); }
        void ShowTrash(object s, RoutedEventArgs e) { _histTrash = true; RefreshHistory(); }
    }
}
