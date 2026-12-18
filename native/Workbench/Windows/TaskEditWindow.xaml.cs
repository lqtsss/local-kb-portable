using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Workbench
{
    public partial class TaskEditWindow : Window
    {
        readonly TaskItem _task;
        readonly List<FileItem> _files = new List<FileItem>();
        public TaskItem Result { get; private set; }

        public TaskEditWindow(TaskItem task)
        {
            InitializeComponent();
            _task = task;

            if (task == null)
            {
                Header.Text = "新建";
                Title = "新建";
            }
            else
            {
                Header.Text = "编辑";
                Title = "编辑";
                TitleBox.Text = task.Title;
                SubsBox.Text = string.Join("\n", task.Subs.Select(s => s.T));
                TimeBox.Text = (task.Start != "" ? task.Start : task.Due).Replace("T", " ");
                NoteBox.Text = task.Note;
                foreach (var f in task.Files) _files.Add(new FileItem { Name = f.Name, Path = f.Path });
                if (task.IsEvent) KindEvent.IsChecked = true; else KindTodo.IsChecked = true;
            }
            RefreshFiles();
            UpdateLabel();
            Loaded += (_, __) => TitleBox.Focus();
            KeyDown += (s, e) => { if (e.Key == Key.Escape) DialogResult = false; if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control) Save(s, null); };
        }

        void OnDrag(object s, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed) { try { DragMove(); } catch { } }
        }

        void KindChanged(object s, RoutedEventArgs e) => UpdateLabel();

        void UpdateLabel()
        {
            if (TimeLabel == null) return;
            TimeLabel.Text = KindEvent.IsChecked == true ? "开始时间" : "截止时间";
        }


        void RefreshFiles()
        {
            FileList.ItemsSource = null;
            FileList.ItemsSource = _files;
            if (FileEmpty != null) FileEmpty.Visibility = _files.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        void AddFile(object s, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog { Title = "选择要关联的文件", Multiselect = true, Filter = "所有文件|*.*" };
            if (dlg.ShowDialog() != true) return;
            foreach (var p in dlg.FileNames)
            {
                if (_files.Exists(f => string.Equals(f.Path, p, StringComparison.OrdinalIgnoreCase))) continue;
                _files.Add(new FileItem { Name = System.IO.Path.GetFileName(p), Path = p });
            }
            RefreshFiles();
        }

        void RemoveFile(object s, RoutedEventArgs e)
        {
            if (s is System.Windows.Controls.Button b && b.Tag is FileItem f)
            {
                _files.Remove(f);
                RefreshFiles();
            }
        }

        void Cancel(object s, RoutedEventArgs e) => DialogResult = false;

        void Save(object s, RoutedEventArgs e)
        {
            var title = TitleBox.Text.Trim();
            if (string.IsNullOrEmpty(title)) title = "未命名";

            var time = TimeBox.Text.Trim();
            if (!string.IsNullOrEmpty(time) && DateTime.TryParse(time, out var dt))
                time = dt.ToString("yyyy-MM-ddTHH:mm:ss");

            var target = _task ?? new TaskItem();
            target.Title = title;
            target.Note = NoteBox.Text.Trim();
            target.Kind = KindEvent.IsChecked == true ? "event" : "todo";

            // 子项：保留原来的勾选状态
            var old = target.Subs.ToDictionary(x => x.T, x => x.Done);
            target.Subs.Clear();
            foreach (var line in SubsBox.Text.Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0))
                target.Subs.Add(new SubItem { T = line, Done = old.TryGetValue(line, out var d) && d });

            if (target.Kind == "event") { target.Start = time; target.Due = time; }
            else { target.Due = time; target.Start = ""; }

            target.Files.Clear();
            foreach (var f in _files) target.Files.Add(f);

            Result = target;
            DialogResult = true;
        }
    }
}