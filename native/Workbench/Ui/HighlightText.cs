using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace Workbench.Ui
{
    /// <summary>
    /// 按检索关键词高亮命中词：不区分大小写，整词命中优先；中文长词在正文里没有整词命中时退回二元字组高亮。
    /// 用法：&lt;ui:HighlightText FullText="{Binding Content}" Keyword="{Binding Query}" .../&gt;
    /// </summary>
    public class HighlightText : TextBlock
    {
        public static readonly DependencyProperty FullTextProperty = DependencyProperty.Register(
            nameof(FullText), typeof(string), typeof(HighlightText),
            new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsMeasure, OnSourceChanged));

        public static readonly DependencyProperty KeywordProperty = DependencyProperty.Register(
            nameof(Keyword), typeof(string), typeof(HighlightText),
            new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsMeasure, OnSourceChanged));

        public static readonly DependencyProperty HighlightBrushProperty = DependencyProperty.Register(
            nameof(HighlightBrush), typeof(Brush), typeof(HighlightText),
            new PropertyMetadata(new SolidColorBrush(Color.FromRgb(0xFF, 0xD9, 0x66))));

        public string FullText
        {
            get => (string)GetValue(FullTextProperty);
            set => SetValue(FullTextProperty, value);
        }

        public string Keyword
        {
            get => (string)GetValue(KeywordProperty);
            set => SetValue(KeywordProperty, value);
        }

        public Brush HighlightBrush
        {
            get => (Brush)GetValue(HighlightBrushProperty);
            set => SetValue(HighlightBrushProperty, value);
        }

        static void OnSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((HighlightText)d).Rebuild();

        // 与切词一致：空白 + 常见中英文标点都当作分隔符
        static readonly Regex Sep = new(@"[\s,，。.;；、/\\|+＋()（）\[\]【】{}""'“”‘’?!？！:：~～\-—]+", RegexOptions.Compiled);

        void Rebuild()
        {
            Inlines.Clear();
            var text = FullText ?? "";
            if (text.Length == 0) return;
            var terms = BuildTerms(text, Keyword);
            if (terms.Count == 0)
            {
                Inlines.Add(new Run(text));
                return;
            }
            var pattern = string.Join("|", terms.OrderByDescending(t => t.Length).Select(Regex.Escape));
            int last = 0;
            try
            {
                foreach (Match m in Regex.Matches(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                {
                    if (m.Length == 0) continue;
                    if (m.Index > last) Inlines.Add(new Run(text.Substring(last, m.Index - last)));
                    Inlines.Add(new Run(m.Value) { Foreground = HighlightBrush, FontWeight = FontWeights.SemiBold });
                    last = m.Index + m.Length;
                }
            }
            catch { }
            if (last < text.Length) Inlines.Add(new Run(text.Substring(last)));
        }

        static List<string> BuildTerms(string text, string query)
        {
            var res = new List<string>();
            if (string.IsNullOrWhiteSpace(query)) return res;
            foreach (var raw in Sep.Split(query))
            {
                var t = raw.Trim();
                if (t.Length == 0) continue;
                if (text.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    res.Add(t);
                }
                else if (t.Length >= 3 && HasCjk(t))
                {
                    // 中文长词没整词命中：退回二元字组，至少让部分命中可见
                    for (int i = 0; i + 1 < t.Length; i++)
                    {
                        var bg = t.Substring(i, 2);
                        if (text.IndexOf(bg, StringComparison.OrdinalIgnoreCase) >= 0) res.Add(bg);
                    }
                }
            }
            return res.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        static bool HasCjk(string s)
        {
            foreach (var c in s) if (c >= 0x4E00 && c <= 0x9FFF) return true;
            return false;
        }
    }
}
