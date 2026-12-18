using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Workbench.Contracts;

namespace Workbench.Views
{
    public partial class FilesPage : PageBase
    {
        bool _watchInit;
        bool _busy;
        CancellationTokenSource _cts;
        List<DocItemDto> _allDocs = new();
        ICollectionView _docView;
        string _filter = "";

        public FilesPage()
        {
            InitializeComponent();
            RefreshCapabilityState();
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            timer.Tick += async (_, __) =>
            {
                if (!IsVisible || _busy) return;
                try { await RefreshWatchAsync(); } catch { }
            };
            timer.Start();
        }

        public override async Task RefreshAsync()
        {
            RefreshCapabilityState();
            try
            {
                var docs = await Api.DocsAsync();
                _allDocs = docs.Items ?? new List<DocItemDto>();
                _docView = CollectionViewSource.GetDefaultView(_allDocs);
                _docView.Filter = FilterDoc;
                DocList.ItemsSource = _docView;
                ApplyFilterUi();
                if (docs.Pending.Count > 0)
                {
                    PendingBox.Visibility = Visibility.Visible;
                    PendingText.Text = $"检测到 {docs.Pending.Count} 个文件在文件夹里但还没入库：" +
                                       string.Join("、", docs.Pending.Take(8)) +
                                       (docs.Pending.Count > 8 ? " …" : "") +
                                       "\n点右上角「扫描 data 目录」即可入库。";
                }
                else
                {
                    PendingBox.Visibility = Visibility.Collapsed;
                }
                await RefreshWatchAsync();
            }
            catch (Exception ex)
            {
                UpStatus.Visibility = Visibility.Visible;
                UpStatus.Foreground = System.Windows.Media.Brushes.OrangeRed;
                UpStatus.Text = "读取文档列表失败：" + ex.Message;
            }
        }

        /// <summary>图片识别两个开关互斥：AI 图片识别（多模态问答模型） / OCR 识别（本地 Windows OCR 或设置里的高精度 OCR 接口）。</summary>
        bool _syncSwitch;

        void OnAiVisionClick(object sender, RoutedEventArgs e)
        {
            if (_syncSwitch) return;
            _syncSwitch = true;
            try
            {
                if (AiVisionSwitch.IsChecked == true) OcrSwitch.IsChecked = false;
            }
            finally { _syncSwitch = false; }
        }

        void OnOcrClick(object sender, RoutedEventArgs e)
        {
            if (_syncSwitch) return;
            _syncSwitch = true;
            try
            {
                if (OcrSwitch.IsChecked == true) AiVisionSwitch.IsChecked = false;
            }
            finally { _syncSwitch = false; }
        }

        /// <summary>导入开关旁显示对应能力是否已就绪；未就绪时开关仍保留，但导入会明确提示原因。</summary>
        void RefreshCapabilityState()
        {
            var c = Api.CapabilityAvailability();
            AiVisionState.Text = c.AiVisionReady ? c.AiLabel : "未配置（点右侧「识别接口设置…」）";
            OcrState.Text = c.OcrReady ? c.OcrLabel : c.OcrLabel + "（点右侧设置）";
            AsrState.Text = c.AsrReady ? "能力已就绪" : "未安装 ASR 能力模块";
            AiVisionSwitch.ToolTip = c.AiVisionReady
                ? "用「设置 → 模型」中配置的多模态问答模型识别图片 / 扫描型 PDF 页面的文字（仅本次导入，与 OCR 识别互斥）"
                : "尚未配置支持图片输入的多模态问答模型：点「识别接口设置…」到「设置 → 模型」选择或添加多模态问答模型，或改用「OCR 识别」";
            OcrSwitch.ToolTip = c.OcrReady
                ? "使用当前 OCR 后端（" + c.OcrLabel + "）识别图片 / 扫描型 PDF 页面的文字（仅本次导入，与 AI 图片识别互斥）；可在「识别接口设置…」切换本地 Windows OCR 或高精度 OCR 接口"
                : "OCR 识别当前不可用：点「识别接口设置…」检查 OCR 后端（本地 Windows OCR 或高精度 OCR 接口配置：Base URL / Key / 模型名）";
            AsrSwitch.ToolTip = c.AsrReady
                ? "对音频 / 视频调用 ASR 模块转写文字（仅本次导入）"
                : "尚未安装 ASR 能力模块；勾选后音频仍会被跳过并提示未安装，安装模块后即可生效";
        }

        void OpenRecSettings(object sender, RoutedEventArgs e)
        {
            if (Window.GetWindow(this) is MainWindow mw)
            {
                mw.ShowPage("settings");
                if (mw.GetPage("settings") is SettingsPage sp) sp.FocusOcrCard();
            }
        }

        ImportOptions CurrentImportOptions() => new ImportOptions
        {
            UseAiVision = AiVisionSwitch.IsChecked == true,
            UseOcr = OcrSwitch.IsChecked == true,
            UseAsr = AsrSwitch.IsChecked == true,
            IndexOtherFiles = true,
            ScanPages = (PagesInput.Text ?? "").Trim(),
        };

        void SetPages3(object sender, RoutedEventArgs e) => PagesInput.Text = "前3页";
        void SetPages5(object sender, RoutedEventArgs e) => PagesInput.Text = "前5页";
        void SetPagesAll(object sender, RoutedEventArgs e) => PagesInput.Text = "";

        // ── 文档筛选 / 空状态 ──
        bool FilterDoc(object o)
        {
            if (o is not DocItemDto d) return false;
            var f = _filter;
            if (string.IsNullOrEmpty(f)) return true;
            // 多个词用空格分隔：全部命中才显示（名称 / 标签 / 来源 / 类型 / 状态）
            foreach (var part in f.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!ContainsText(d.Name, part) && !ContainsText(d.TagsText, part) && !ContainsText(d.FolderText, part)
                    && !ContainsText(d.Type, part) && !ContainsText(d.StateText, part))
                    return false;
            }
            return true;
        }

        static bool ContainsText(string hay, string needle) =>
            !string.IsNullOrEmpty(hay) && hay.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;

        void OnFilterChanged(object sender, TextChangedEventArgs e)
        {
            _filter = (FilterInput.Text ?? "").Trim();
            _docView?.Refresh();
            ApplyFilterUi();
        }

        void OnFilterClear(object sender, RoutedEventArgs e)
        {
            FilterInput.Text = "";
            FilterInput.Focus();
        }

        void ApplyFilterUi()
        {
            int total = _allDocs.Count;
            int shown = 0;
            if (_docView != null) foreach (var _ in _docView) shown++;
            int chunkSum = _allDocs.Sum(d => d.Chunks);
            FileCount.Text = _filter.Length == 0
                ? $"{total} 个文档 · {chunkSum} 个分块"
                : $"筛选 {shown} / {total} 个文档 · {chunkSum} 个分块";
            FilterClearBtn.Visibility = (FilterInput.Text ?? "").Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (total == 0)
            {
                ListEmptyIcon.Text = "\uE7C3";
                ListEmptyTitle.Text = "还没有文档";
                ListEmptyHint.Text = "点上方「选择文件…」「选择文件夹…」，或把文件 / 文件夹直接拖到这里\n也可以把文件放进 data 目录后点「扫描 data 目录」";
                ListEmpty.Visibility = Visibility.Visible;
            }
            else if (shown == 0)
            {
                ListEmptyIcon.Text = "\uE721";
                ListEmptyTitle.Text = "没有匹配的文档";
                ListEmptyHint.Text = "换个关键词试试（支持按名称 / 标签 / 来源 / 类型筛选），或点右侧 ✕ 清空筛选";
                ListEmpty.Visibility = Visibility.Visible;
            }
            else
            {
                ListEmpty.Visibility = Visibility.Collapsed;
            }
        }

        // ── 拖拽导入：把文件 / 文件夹从资源管理器拖到本页 ──
        void OnDragOver(object sender, DragEventArgs e)
        {
            if (_busy || !e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effects = DragDropEffects.None;
                DropHint.Visibility = Visibility.Collapsed;
                e.Handled = true;
                return;
            }
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
            DropHint.Visibility = Visibility.Visible;
        }

        void OnDragLeave(object sender, DragEventArgs e)
        {
            DropHint.Visibility = Visibility.Collapsed;
        }

        async void OnDrop(object sender, DragEventArgs e)
        {
            DropHint.Visibility = Visibility.Collapsed;
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            e.Handled = true;
            if (_busy)
            {
                SetStatus("正在导入中，请等当前导入完成后再拖入", true);
                return;
            }
            var dropped = (e.Data.GetData(DataFormats.FileDrop) as string[]) ?? Array.Empty<string>();
            var paths = dropped.Where(p => File.Exists(p) || Directory.Exists(p)).ToList();
            if (paths.Count == 0) return;
            await ImportPathsAsync(paths);
        }

        void SetBusy(bool busy)
        {
            _busy = busy;
            CancelImportBtn.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            // 导入期间禁用入口按钮，避免"点了没反应"的错觉
            PickFilesBtn.IsEnabled = !busy;
            PickFolderBtn.IsEnabled = !busy;
            ScanDirBtn.IsEnabled = !busy;
            ImportPathBtn.IsEnabled = !busy;
            if (!busy)
            {
                _cts?.Dispose();
                _cts = null;
            }
        }

        void OnCancelImport(object sender, RoutedEventArgs e)
        {
            var c = _cts;
            if (c == null || c.IsCancellationRequested) return;
            try
            {
                c.Cancel();
                SetStatus("正在取消…已入库的文档会保留");
            }
            catch { }
        }

        async Task RefreshWatchAsync()
        {
            var w = await Api.WatchAsync();
            _watchInit = true;
            try { WatchToggle.IsChecked = w.Enabled; } finally { _watchInit = false; }
            WatchInfo.Text = w.Enabled
                ? $"每 {w.Interval} 秒扫描一次 · 上次扫描 {w.LastScan}"
                : "未开启 · 打开后丢进 data 目录的文件会自动入库";
            WatchEvents.Text = w.Events.Count > 0 ? w.Events[0].T + "  " + w.Events[0].Text : "";
        }

        async void OnWatchToggleClick(object sender, RoutedEventArgs e)
        {
            if (_watchInit) return;
            try
            {
                await Api.SetWatchAsync(WatchToggle.IsChecked == true);
                await RefreshWatchAsync();
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "自动监控");
            }
        }

        void SetStatus(string text, bool error = false)
        {
            UpStatus.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
            UpStatus.Foreground = error
                ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0x8C, 0x9B))
                : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x7F, 0xE0, 0xFF));
            UpStatus.Text = text;
        }

        // ── 选择文件：走 /api/upload ──
        void PickFiles(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择要入库的文件（可多选）",
                Multiselect = true,
                Filter = "文档 / 图片 / 音频|*.md;*.txt;*.html;*.htm;*.pdf;*.docx;*.xlsx;*.epub;*.csv;*.json;*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.wav;*.mp3;*.m4a;*.flac;*.ogg|所有文件|*.*",
            };
            if (dlg.ShowDialog() != true) return;
            _ = UploadFilesAsync(dlg.FileNames);
        }

        // ── 同名文档「重新识别并替换」确认与结果汇总 ──
        static List<(string name, string change)> ParseConflicts(System.Text.Json.Nodes.JsonObject r)
        {
            var list = new List<(string, string)>();
            if (r?["conflicts"] is not System.Text.Json.Nodes.JsonArray arr) return list;
            foreach (var x in arr)
            {
                if (x is not System.Text.Json.Nodes.JsonObject o) continue;
                list.Add((o["name"]?.GetValue<string>() ?? "", o["change"]?.GetValue<string>() ?? "识别参数已变化"));
            }
            return list;
        }

        static bool ConfirmReplace(List<(string name, string change)> conflicts, string title)
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"检测到 {conflicts.Count} 个同名文档，识别参数或文件有变化：");
            foreach (var c in conflicts.Take(6))
                sb.AppendLine($"· {c.name}：{c.change}");
            if (conflicts.Count > 6) sb.AppendLine($"……等共 {conflicts.Count} 个");
            sb.AppendLine();
            sb.AppendLine("是否重新识别并替换这些旧文档？");
            sb.AppendLine("· 先按新参数重新处理，成功后再删除旧文档（重新处理失败时旧文档保留）；");
            sb.AppendLine("· 已经识别过的页面也会重新跑一遍，如使用高精度 OCR 接口或 AI 多模态模型，可能再次产生费用。");
            return MessageBox.Show(sb.ToString(), title + " · 重新识别并替换", MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK;
        }

        static (string msg, bool hasFailed) BuildImportSummary(System.Text.Json.Nodes.JsonObject r, int declined)
        {
            int found = r["found"]?.GetValue<int>() ?? 0;
            int skipped = r["skipped"]?.GetValue<int>() ?? 0;
            int skippedImg = r["skipped_images"]?.GetValue<int>() ?? 0;
            int skippedAudio = r["skipped_audio"]?.GetValue<int>() ?? 0;
            int scannedMeta = r["scanned_meta"]?.GetValue<int>() ?? 0;
            int replaced = r["replaced"]?.GetValue<int>() ?? 0;
            int failed = r["failed"] is System.Text.Json.Nodes.JsonArray fa ? fa.Count : 0;
            string firstErr = r["failed"] is System.Text.Json.Nodes.JsonArray fa2 && fa2.Count > 0 && fa2[0] is System.Text.Json.Nodes.JsonObject fo
                ? fo["error"]?.GetValue<string>() : null;
            var addedArr = r["added"] is System.Text.Json.Nodes.JsonArray ad ? ad : null;
            int addedCount = addedArr?.Count ?? 0;
            int metaCount = addedArr?.Count(x => (x?["kind"]?.GetValue<string>() ?? "") == "meta") ?? 0;
            var notes = new List<string>();
            if (addedArr != null)
            {
                foreach (var x in addedArr)
                {
                    if (x is not System.Text.Json.Nodes.JsonObject xo) continue;
                    var note = xo["note"]?.GetValue<string>();
                    if (string.IsNullOrEmpty(note)) continue;
                    var nm = xo["name"]?.GetValue<string>() ?? "";
                    notes.Add($"{nm}：{note}");
                }
            }
            var msg = $"完成：发现 {found} 个，新入库 {addedCount} 个" + (metaCount > 0 ? $"（其中仅文件名/格式 {metaCount} 个）" : "") + $"，跳过已存在 {skipped} 个";
            if (replaced > 0) msg += $"，其中重新识别并替换旧文档 {replaced} 个";
            if (declined > 0) msg += $"，{declined} 个同名文档参数有变化未替换（重新导入并确认即可替换）";
            if (scannedMeta > 0) msg += $"，扫描型未识别 {scannedMeta} 个（已按仅文件名入库，勾选识别后重新导入同名文件会自动替换）";
            if (skippedImg > 0) msg += $"，图片未导入 {skippedImg} 个（未选识别方式）";
            if (skippedAudio > 0) msg += $"，音频未导入 {skippedAudio} 个（未开启 ASR）";
            if (failed > 0) msg += $"，失败 {failed} 个" + (string.IsNullOrEmpty(firstErr) ? "" : $"（首个：{firstErr}）");
            if (notes.Count > 0) msg += "；" + string.Join("；", notes.Take(3));
            return (msg, failed > 0);
        }

        async Task UploadFilesAsync(string[] files)
        {
            if (_busy) return;
            SetBusy(true);
            var cts = new CancellationTokenSource();
            _cts = cts;
            int ok = 0, fail = 0, meta = 0, replaced = 0, declined = 0;
            bool canceled = false;
            var errs = new List<string>();
            var notes = new List<string>();
            var conflicts = new List<(string path, string name, string change)>();
            var opt = CurrentImportOptions();
            try
            {
                for (int i = 0; i < files.Length; i++)
                {
                    if (cts.IsCancellationRequested) { canceled = true; break; }
                    var name = System.IO.Path.GetFileName(files[i]);
                    SetStatus($"正在上传（{i + 1}/{files.Length}）：{name} …");
                    try
                    {
                        var r = await Api.UploadAsync(files[i], opt, new Progress<string>(msg => SetStatus($"（{i + 1}/{files.Length}）{msg}")), cts.Token);
                        if (r?["conflict"]?.GetValue<bool>() == true)
                        {
                            conflicts.Add((files[i], name, r?["change"]?.GetValue<string>() ?? "识别参数已变化"));
                            continue;
                        }
                        ok++;
                        if ((r?["kind"]?.GetValue<string>() ?? "") == "meta") meta++;
                        if (r?["replaced"]?.GetValue<bool>() == true) replaced++;
                        var note = r?["note"]?.GetValue<string>();
                        if (!string.IsNullOrEmpty(note)) notes.Add($"{name}：{note}");
                    }
                    catch (OperationCanceledException) { canceled = true; break; }
                    catch (Exception ex)
                    {
                        fail++;
                        errs.Add($"{name}：{ex.Message}");
                    }
                }
                if (conflicts.Count > 0 && !cts.IsCancellationRequested)
                {
                    if (ConfirmReplace(conflicts.Select(c => (c.name, c.change)).ToList(), "选择文件"))
                    {
                        opt.ReplaceOnChange = true;
                        for (int i = 0; i < conflicts.Count; i++)
                        {
                            if (cts.IsCancellationRequested) { canceled = true; break; }
                            var c = conflicts[i];
                            SetStatus($"正在重新识别并替换（{i + 1}/{conflicts.Count}）：{c.name} …");
                            try
                            {
                                var r = await Api.UploadAsync(c.path, opt, new Progress<string>(msg => SetStatus($"（{i + 1}/{conflicts.Count}）{msg}")), cts.Token);
                                if (r?["conflict"]?.GetValue<bool>() == true) { declined++; continue; }
                                ok++;
                                if (r?["replaced"]?.GetValue<bool>() == true) replaced++;
                                var note = r?["note"]?.GetValue<string>();
                                if (!string.IsNullOrEmpty(note)) notes.Add($"{c.name}：{note}");
                            }
                            catch (OperationCanceledException) { canceled = true; break; }
                            catch (Exception ex)
                            {
                                fail++;
                                errs.Add($"{c.name}：{ex.Message}");
                            }
                        }
                    }
                    else declined = conflicts.Count;
                }
                var msg = (canceled ? $"已取消导入：完成 {ok} 个" : $"完成：成功 {ok} 个");
                if (meta > 0) msg += $"（其中仅文件名/格式 {meta} 个）";
                if (replaced > 0) msg += $"，重新识别并替换旧文档 {replaced} 个";
                if (declined > 0) msg += $"，{declined} 个同名文档参数有变化未替换（重新导入并确认即可替换）";
                if (fail > 0) msg += $"，失败 {fail} 个（{string.Join("；", errs.Take(3))}）";
                if (notes.Count > 0) msg += "；" + string.Join("；", notes.Take(2));
                if (canceled) msg += " · 已入库的文档保留";
                SetStatus(msg, fail > 0 && ok == 0);
            }
            finally
            {
                SetBusy(false);
            }
            await RefreshAsync();
            if (Window.GetWindow(this) is MainWindow mw) await mw.RefreshStatusAsync();
        }

        // ── 选择文件夹：走 /api/import ──
        void PickFolder(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "选择要导入的文件夹（会递归扫描）" };
            if (dlg.ShowDialog() != true) return;
            _ = ImportPathsAsync(new List<string> { dlg.FolderName });
        }

        void ImportByPath(object sender, RoutedEventArgs e) => _ = ImportInputPathAsync();

        void PathInputKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) { _ = ImportInputPathAsync(); e.Handled = true; }
        }

        async Task ImportInputPathAsync()
        {
            var path = (PathInput.Text ?? "").Trim().Trim('"');
            if (path.Length == 0) return;
            await ImportPathsAsync(new List<string> { path });
            PathInput.Text = "";
        }

        async Task ImportPathsAsync(List<string> paths)
        {
            if (_busy) return;
            SetBusy(true);
            var cts = new CancellationTokenSource();
            _cts = cts;
            try
            {
                var opt = CurrentImportOptions();
                SetStatus($"正在导入 {paths.Count} 个路径（文档会切块并向量化，可能要一会儿）…");
                var r = await Api.ImportAsync(paths, opt, new Progress<string>(s => SetStatus(s)), cts.Token);
                int declined = 0;
                var conflicts = ParseConflicts(r);
                if (conflicts.Count > 0 && !cts.IsCancellationRequested)
                {
                    if (ConfirmReplace(conflicts, "按路径导入"))
                    {
                        // 同一个文件夹再跑一遍：参数没变的文档按原规则跳过，只有变化的那几个会重新识别并替换旧文档
                        opt.ReplaceOnChange = true;
                        int prevReplaced = r["replaced"]?.GetValue<int>() ?? 0;
                        SetStatus($"正在重新识别并替换 {conflicts.Count} 个同名文档…");
                        var r2 = await Api.ImportAsync(paths, opt, new Progress<string>(s => SetStatus(s)), cts.Token);
                        if (prevReplaced > 0) r2["replaced"] = (r2["replaced"]?.GetValue<int>() ?? 0) + prevReplaced;
                        r = r2;
                    }
                    else declined = conflicts.Count;
                }
                var (msg, hasFailed) = BuildImportSummary(r, declined);
                SetStatus(msg, hasFailed);
            }
            catch (OperationCanceledException)
            {
                SetStatus("已取消导入（已完成入库的文档保留）");
            }
            catch (Exception ex)
            {
                SetStatus("导入失败：" + ex.Message, true);
            }
            finally
            {
                SetBusy(false);
            }
            await RefreshAsync();
            if (Window.GetWindow(this) is MainWindow mw) await mw.RefreshStatusAsync();
        }

        async void ScanDataDir(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            SetBusy(true);
            try
            {
                SetStatus("正在扫描 data 目录并入库 …");
                var r = await Api.ScanAsync();
                int added = r["added"]?.AsArray().Count ?? 0;
                int failed = r["failed"]?.AsArray().Count ?? 0;
                SetStatus($"扫描完成：新入库 {added} 个" + (failed > 0 ? $"，失败 {failed} 个" : ""), failed > 0 && added == 0);
            }
            catch (Exception ex)
            {
                SetStatus("扫描失败：" + ex.Message, true);
            }
            finally { SetBusy(false); }
            await RefreshAsync();
            if (Window.GetWindow(this) is MainWindow mw) await mw.RefreshStatusAsync();
        }

        // ── 选择 / 标签 ──
        void OnDocSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            int n = DocList.SelectedItems.Count;
            SelInfo.Text = n == 0 ? "未选择" : $"已选 {n} 个";
            TagInput.IsEnabled = n > 0;
            TagAddBtn.IsEnabled = n > 0;
            TagDelBtn.IsEnabled = n > 0;
        }

        List<string> SelectedIds() => DocList.SelectedItems.Cast<DocItemDto>().Select(d => d.DocId).ToList();

        static List<string> SplitTags(string text) =>
            (text ?? "").Split(new[] { ',', '，', ';', '；', ' ' , '\t' }, StringSplitOptions.RemoveEmptyEntries)
                        .Select(s => s.Trim()).Where(s => s.Length > 0).Distinct().ToList();

        async void TagAdd(object sender, RoutedEventArgs e) => await TagOpAsync("add");
        async void TagRemove(object sender, RoutedEventArgs e) => await TagOpAsync("remove");

        void TagInputKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) { TagAdd(sender, e); e.Handled = true; }
        }

        async Task TagOpAsync(string op)
        {
            var ids = SelectedIds();
            if (ids.Count == 0) return;
            var tags = SplitTags(TagInput.Text);
            if (tags.Count == 0) { SetStatus("先在标签框里输入标签（逗号分隔）", true); return; }
            try
            {
                await Api.TagsUpdateAsync(ids, tags, op);
                TagInput.Text = "";
                await RefreshAsync();
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "标签");
            }
        }

        async void DeleteDoc(object sender, RoutedEventArgs e)
        {
            if (sender is not Button b || b.Tag is not DocItemDto d) return;
            if (MessageBox.Show($"删除「{d.Name}」及其分块？", "删除文档", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
            try
            {
                await Api.DeleteDocAsync(d.DocId);
                await RefreshAsync();
                if (Window.GetWindow(this) is MainWindow mw) await mw.RefreshStatusAsync();
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "删除文档");
            }
        }
    }
}
