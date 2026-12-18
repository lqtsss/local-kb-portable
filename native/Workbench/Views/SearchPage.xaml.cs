using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Workbench.Views
{
    public class HitView
    {
        public string Doc { get; set; } = "";
        public string ChunkText { get; set; } = "";
        public string ScoreText { get; set; } = "";
        public string Folder { get; set; } = "";
        public bool HasFolder => !string.IsNullOrEmpty(Folder);
        public string Content { get; set; } = "";
        /// <summary>本次检索关键词：传给 HighlightText 高亮命中词。</summary>
        public string Query { get; set; } = "";
    }

    public partial class SearchPage : PageBase
    {
        readonly List<string> _folders = new();
        readonly List<string> _history = new();   // 会话内最近检索（最多 6 条）
        const int MaxHistory = 6;
        bool _busy;
        readonly DispatcherTimer _toastTimer;
        Button _copyBtn;
        object _copyBtnOld;

        // 空状态图标用 Segoe MDL2 Assets 字形（WPF 里彩色 emoji 在深色背景上会渲染成黑色看不清）
        static readonly (string icon, string title, string hint) EmptyIdle =
            ("\uE721", "输入关键词开始检索", "关键词 + 语义混合检索，命中片段里的关键词会高亮显示\n例如：四六级 考生须知 · 线性代数 考试大纲");

        static readonly (string icon, string title, string hint) EmptyNeedQuery =
            ("\uE70F", "先输入要搜索的关键词", "回车立即检索；Ctrl + Enter 检索并交给问答模型生成回答");

        static readonly (string icon, string title, string hint) EmptyNoHits =
            ("\uE721", "没有找到相关内容", "· 试试更短的关键词，或换个同义词\n· 把来源范围切回「全部来源」\n· 确认相关文档已经入库（文件页）");

        static readonly (string icon, string title, string hint) EmptyFailed =
            ("\uE7BA", "检索失败", "请稍后重试；若持续失败，可在「概览」页查看知识库运行状态");

        readonly (string icon, string title, string hint) _emptyAfterAsk =
            ("\uE721", "没有检索到参考片段", "换个关键词再试；回答可能没有依据，请谨慎参考");

        public SearchPage()
        {
            InitializeComponent();
            _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
            _toastTimer.Tick += OnToastTick;
            SetEmpty(EmptyIdle);
        }

        /// <summary>供主窗口快捷键（Ctrl+F / Ctrl+K）调用：跳到检索台并聚焦输入框。</summary>
        public void FocusQuery()
        {
            QueryInput.Focus();
            Keyboard.Focus(QueryInput);
            QueryInput.SelectAll();
        }

        public override async Task RefreshAsync()
        {
            try
            {
                var folders = await Api.FoldersAsync();
                var cur = SelectedFolder();
                _folders.Clear();
                ScopeCombo.Items.Clear();
                ScopeCombo.Items.Add(new ComboBoxItem { Content = "全部来源" });
                _folders.Add("");
                foreach (var (name, cnt) in folders)
                {
                    ScopeCombo.Items.Add(new ComboBoxItem { Content = $"{name}（{cnt}）" });
                    _folders.Add(name);
                }
                int idx = _folders.IndexOf(cur);
                ScopeCombo.SelectedIndex = idx >= 0 ? idx : 0;
            }
            catch
            {
                if (ScopeCombo.Items.Count == 0) ScopeCombo.Items.Add(new ComboBoxItem { Content = "全部来源" });
                ScopeCombo.SelectedIndex = 0;
            }
        }

        string SelectedFolder()
        {
            int i = ScopeCombo.SelectedIndex;
            return i >= 0 && i < _folders.Count ? _folders[i] : "";
        }

        int SelectedTop()
        {
            int[] tops = { 5, 8, 12, 20 };
            int i = TopCombo.SelectedIndex;
            return i >= 0 && i < tops.Length ? tops[i] : 5;
        }

        void QueryKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                // Ctrl+Enter 直接「生成回答」，Enter 只检索
                if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control) OnAskClick(sender, e);
                else OnSearchClick(sender, e);
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                if (QueryInput.Text.Length > 0) QueryInput.Text = "";
                e.Handled = true;
            }
        }

        async void OnSearchClick(object sender, RoutedEventArgs e)
        {
            var q = (QueryInput.Text ?? "").Trim();
            if (q.Length == 0)
            {
                // 以前是静默无反应，这里明确提示并聚焦输入框
                HitsMeta.Text = "";
                SetEmpty(EmptyNeedQuery);
                QueryInput.Focus();
                return;
            }
            if (_busy) return;
            _busy = true;
            SearchBtn.IsEnabled = false; AskBtn.IsEnabled = false;
            SearchBtn.Content = "检索中…";
            HitsMeta.Text = "检索中…";
            var sw = Stopwatch.StartNew();
            try
            {
                var r = await Api.SearchAsync(q, SelectedTop(), SelectedFolder());
                AnsCard.Visibility = Visibility.Collapsed;
                BindHits(r.Hits, q);
                HitsMeta.Text = $"{r.Hits.Count} 条 · {sw.Elapsed.TotalSeconds:F1}s";
                RememberQuery(q);
            }
            catch (Exception ex)
            {
                HitsMeta.Text = "失败";
                HitsList.ItemsSource = null;
                SetEmpty(EmptyFailed);
                MessageBox.Show(ex.Message, "检索");
            }
            finally
            {
                _busy = false;
                SearchBtn.IsEnabled = true; AskBtn.IsEnabled = true;
                SearchBtn.Content = "检索";
            }
        }

        async void OnAskClick(object sender, RoutedEventArgs e)
        {
            var q = (QueryInput.Text ?? "").Trim();
            if (q.Length == 0)
            {
                HitsMeta.Text = "";
                SetEmpty(EmptyNeedQuery);
                QueryInput.Focus();
                return;
            }
            if (_busy) return;
            _busy = true;
            SearchBtn.IsEnabled = false; AskBtn.IsEnabled = false;
            AskBtn.Content = "生成中…";
            AnsCard.Visibility = Visibility.Visible;
            AnsMeta.Text = "生成中…（先检索再调生成接口，稍等）";
            AnsText.Text = "";
            HitsMeta.Text = "检索中…";
            try
            {
                var r = await Api.AskAsync(q, SelectedTop(), SelectedFolder());
                AnsText.Text = string.IsNullOrWhiteSpace(r.Answer) ? "（模型没有返回内容）" : r.Answer;
                AnsMeta.Text = $"依据 {r.Hits.Count} 条片段生成";
                if (r.Hits == null || r.Hits.Count == 0) SetEmpty(_emptyAfterAsk);
                else BindHits(r.Hits, q);
                HitsMeta.Text = $"{r.Hits.Count} 条参考片段";
                RememberQuery(q);
            }
            catch (Exception ex)
            {
                AnsMeta.Text = "生成失败";
                AnsText.Text = ex.Message;
            }
            finally
            {
                _busy = false;
                SearchBtn.IsEnabled = true; AskBtn.IsEnabled = true;
                AskBtn.Content = "生成回答";
            }
        }

        void BindHits(List<HitDto> hits, string query)
        {
            if (hits == null || hits.Count == 0)
            {
                HitsList.ItemsSource = null;
                SetEmpty(EmptyNoHits);
                return;
            }
            EmptyState.Visibility = Visibility.Collapsed;
            HitsList.ItemsSource = hits.Select(h => new HitView
            {
                Doc = h.Doc,
                ChunkText = "#" + h.Chunk,
                ScoreText = "score " + h.Score.ToString("0.000"),
                Folder = h.Folder ?? "",
                Content = h.Content ?? "",
                Query = query ?? "",
            }).ToList();
            HitsScroll.ScrollToTop();
        }

        void SetEmpty((string icon, string title, string hint) s)
        {
            EmptyIcon.Text = s.icon;
            EmptyTitle.Text = s.title;
            EmptyHint.Text = s.hint;
            EmptyState.Visibility = Visibility.Visible;
        }

        void RememberQuery(string q)
        {
            _history.RemoveAll(x => string.Equals(x, q, StringComparison.OrdinalIgnoreCase));
            _history.Insert(0, q);
            if (_history.Count > MaxHistory) _history.RemoveRange(MaxHistory, _history.Count - MaxHistory);
            HistoryList.ItemsSource = _history.ToList();
            HistoryPanel.Visibility = _history.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        void OnHistoryClick(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string q)
            {
                QueryInput.Text = q;
                QueryInput.CaretIndex = q.Length;
                OnSearchClick(sender, e);
            }
        }

        void OnCopyHit(object sender, RoutedEventArgs e)
        {
            if (sender is not Button b || b.Tag is not HitView hv) return;
            try
            {
                Clipboard.SetText(hv.Content ?? "");
            }
            catch
            {
                MessageBox.Show("剪贴板暂时被其他程序占用，请稍后再点一次。", "复制");
                return;
            }
            if (_copyBtn != null) _copyBtn.Content = _copyBtnOld;
            _copyBtn = b;
            _copyBtnOld = b.Content;
            b.Content = "已复制 ✓";
            CopyToast.Visibility = Visibility.Visible;
            _toastTimer.Stop();
            _toastTimer.Start();
        }

        void OnToastTick(object sender, EventArgs e)
        {
            _toastTimer.Stop();
            if (_copyBtn != null) { _copyBtn.Content = _copyBtnOld; _copyBtn = null; }
            CopyToast.Visibility = Visibility.Collapsed;
        }
    }
}
