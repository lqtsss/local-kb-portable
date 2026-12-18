using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Workbench.Views
{
    public partial class OverviewPage : PageBase
    {
        public OverviewPage()
        {
            InitializeComponent();
        }

        public override async Task RefreshAsync()
        {
            try
            {
                var st = await Api.StatusAsync();
                ErrBanner.Visibility = Visibility.Collapsed;
                if (Window.GetWindow(this) is MainWindow mw) mw.ApplyStatus(st);
                Render(st);
            }
            catch (Exception ex)
            {
                ErrBanner.Text = "知识库尚未就绪：" + ex.Message + "\n（可在「设置」里查看内置向量环境状态）";
                ErrBanner.Visibility = Visibility.Visible;
            }
        }

        void Render(StatusDto st)
        {
            CardDocs.Text = st.Stats.Docs.ToString();
            CardChunks.Text = st.Stats.Chunks.ToString();
            CardModels.Text = st.EmbedDim > 0 ? st.EmbedDim.ToString() : "—";
            var ready = st.Providers.Count(p => p.Ready);
            CardIfaces.Text = $"{ready}/{st.Providers.Count}";

            SvcNote.Text = string.IsNullOrEmpty(st.Kb.Name) ? "" : "知识库：" + st.Kb.Name;
            SvcList.Children.Clear();

            var embed = st.Providers.Find(p => p.Kind == "embedding");
            var chat = st.Providers.Find(p => p.Kind == "chat" && p.InUse);
            bool embedOk = embed != null && embed.Ready && st.IndexMatched;
            AddRow("向量模型", embed?.Label ?? "—", embedOk,
                string.IsNullOrEmpty(st.IndexNote) ? (embed?.Note ?? "") : st.IndexNote, null);
            AddRow("问答模型", chat?.Label ?? "不生成", chat == null || chat.Ready, chat?.Note ?? "", null);
            AddRow("运行环境", st.Runtime.Name + " · " + st.Runtime.Detail, st.Runtime.Online, st.Runtime.Model, null);
            AddRow("知识库", st.Kb.Name, true, "本地数据库 · 无需 Python / Ollama", null);

            ProvList.ItemsSource = st.Providers;

            // ── 参数 ──
            ParamsGrid.Children.Clear();
            var k = st.Kb;
            foreach (var (name, val) in new (string, string)[]
            {
                ("分块长度", k.ChunkSize.ToString()),
                ("分块重叠", k.ChunkOverlap.ToString()),
                ("稠密召回", k.TopKDense.ToString()),
                ("稀疏召回", k.TopKSparse.ToString()),
                ("最终片段", k.TopMFinal.ToString()),
            })
            {
                var sp = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
                sp.Children.Add(new TextBlock { Text = name, Foreground = (Brush)FindResource("Muted"), FontSize = 11.5 });
                sp.Children.Add(new TextBlock { Text = val, Foreground = (Brush)FindResource("Txt"), FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 3, 0, 0) });
                ParamsGrid.Children.Add(sp);
            }
            DataDirText.Text = "数据目录：" + st.DataDir;
            IndexDirText.Text = "知识库数据库：" + st.IndexDir;
        }

        void AddRow(string label, string value, bool ok, string note, FrameworkElement extra)
        {
            var row = new Grid { Margin = new Thickness(0, 4, 0, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var bulb = new Ellipse
            {
                Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center,
                Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(ok ? "#4ADE80" : "#FF6B81")),
            };
            row.Children.Add(bulb);

            var lbl = new TextBlock
            {
                Text = label, FontWeight = FontWeights.SemiBold, FontSize = 12.5,
                Foreground = (Brush)FindResource("Txt"), Margin = new Thickness(9, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(lbl, 1);
            row.Children.Add(lbl);

            var val = new TextBlock
            {
                Text = value, Foreground = (Brush)FindResource("Muted"), FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetColumn(val, 2);
            row.Children.Add(val);

            var nt = new TextBlock
            {
                Text = note, Foreground = (Brush)FindResource("Muted"), FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 8, 0),
            };
            Grid.SetColumn(nt, 3);
            row.Children.Add(nt);

            if (extra != null)
            {
                Grid.SetColumn(extra, 4);
                row.Children.Add(extra);
            }
            SvcList.Children.Add(row);
        }
    }
}
