using System.Windows;
using System.Windows.Controls;

namespace Workbench.Ui
{
    /// <summary>
    /// 带占位提示（Placeholder）的单行输入框：文本为空时在框内显示灰色提示文字，输入内容后自动隐藏。
    /// 样式见 App.xaml 的 WbInputPh（基于 WbInput 的配色与尺寸）。
    /// </summary>
    public class PlaceholderTextBox : TextBox
    {
        public static readonly DependencyProperty PlaceholderProperty = DependencyProperty.Register(
            nameof(Placeholder), typeof(string), typeof(PlaceholderTextBox), new PropertyMetadata(""));

        public string Placeholder
        {
            get => (string)GetValue(PlaceholderProperty);
            set => SetValue(PlaceholderProperty, value);
        }
    }
}
