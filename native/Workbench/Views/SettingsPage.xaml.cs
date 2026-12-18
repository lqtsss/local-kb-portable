using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Workbench.Contracts;

namespace Workbench.Views
{
    public sealed class ModelOption
    {
        public string Text { get; set; } = "";
        /// <summary>select | none | ext | ollama | add_openai</summary>
        public string Action { get; set; } = "select";
        public ModelProfile Profile { get; set; }
        public string Dir { get; set; } = "";
        public int Dim { get; set; }
        public string Pooling { get; set; } = "cls";
        public string Tokenizer { get; set; } = "bert";
        public string QueryPrefix { get; set; } = "";
        public string OllamaModel { get; set; } = "";
        public override string ToString() => Text;
    }

    public partial class SettingsPage : PageBase
    {
        bool _init;
        bool _loading;
        bool _rebuildBusy;
        KbModelConfig _cfg = new();
        DiscoveredModels _discovered = new();
        List<ModelOption> _embedOptions = new();
        List<ModelOption> _chatOptions = new();
        string _editTarget = "embed";

        public SettingsPage()
        {
            InitializeComponent();
        }

        public override async Task RefreshAsync()
        {
            _loading = true;
            try
            {
                _init = true;
                try { StickyToggle.IsChecked = App.StickyEnabled; } finally { _init = false; }
                StickyHint.Text = App.StickyVisible
                    ? "当前状态：悬浮便签已显示"
                    : "当前状态：悬浮便签已隐藏（打开上面的开关即可显示）";
                RefreshSystemUi();

                _cfg = ModelConfigStore.Load();
                _discovered = await Task.Run(() => LocalKb.Instance.DiscoverModels());
                var ep = _cfg.Embed.ActiveProfile;
                var cp = _cfg.Chat.ActiveProfile;
                _editTarget = (cp != null && IsEditable(cp.Kind)) ? "chat" : "embed";
                PopulateCombosLocked();
                UpdateEditors();
                UpdateHint();
                LoadOcrUi();
                await RefreshStatesAsync();
            }
            finally
            {
                _loading = false;
            }
        }

        static bool IsEditable(string kind) => kind == "openai" || kind == "ollama";
        static bool IsEmbedModelName(string name) =>
            name != null && (name.IndexOf("embed", StringComparison.OrdinalIgnoreCase) >= 0
                          || name.IndexOf("bge", StringComparison.OrdinalIgnoreCase) >= 0
                          || name.IndexOf("m3", StringComparison.OrdinalIgnoreCase) >= 0
                          || name.IndexOf("e5", StringComparison.OrdinalIgnoreCase) >= 0
                          || name.IndexOf("gte", StringComparison.OrdinalIgnoreCase) >= 0
                          || name.IndexOf("minilm", StringComparison.OrdinalIgnoreCase) >= 0);

        void PopulateCombosLocked()
        {
            _embedOptions = BuildEmbedOptions();
            EmbedCombo.ItemsSource = _embedOptions;
            EmbedCombo.SelectedIndex = FindEmbedSelection();

            _chatOptions = BuildChatOptions();
            ChatCombo.ItemsSource = _chatOptions;
            ChatCombo.SelectedIndex = FindChatSelection();
        }

        List<ModelOption> BuildEmbedOptions()
        {
            var list = new List<ModelOption>();
            var active = _cfg.Embed.ActiveProfile;
            foreach (var p in _cfg.Embed.Profiles)
            {
                if (p.Kind == "none") continue;
                list.Add(new ModelOption
                {
                    Text = string.IsNullOrEmpty(p.Label) ? $"{p.Kind} · {p.Model}" : p.Label,
                    Action = "select",
                    Profile = p,
                });
            }
            foreach (var ext in _discovered.External)
            {
                if (_cfg.Embed.Profiles.Any(p => p.Kind == "onnx" && string.Equals(p.Dir, ext.Dir, StringComparison.OrdinalIgnoreCase)))
                    continue;
                list.Add(new ModelOption
                {
                    Text = $"本地 ONNX · {ext.Label}（{(ext.Dim > 0 ? ext.Dim + " 维" : "维度自动")}）",
                    Action = "ext", Dir = ext.Dir, Dim = ext.Dim, Pooling = ext.Pooling,
                    Tokenizer = ext.Tokenizer, QueryPrefix = ext.QueryPrefix,
                });
            }
            foreach (var m in _discovered.OllamaModels.Where(IsEmbedModelName))
            {
                if (_cfg.Embed.Profiles.Any(p => p.Kind == "ollama" && p.Model == m)) continue;
                list.Add(new ModelOption { Text = $"本机 Ollama · {m}", Action = "ollama", OllamaModel = m });
            }
            list.Add(new ModelOption { Text = "＋ 添加 OpenAI 兼容向量接口…", Action = "add_openai" });
            list.Add(new ModelOption
            {
                Text = "仅 BM25 · 不用向量模型（最省资源）",
                Action = "none",
                Profile = _cfg.Embed.Profiles.FirstOrDefault(p => p.Kind == "none") ?? new ModelProfile { Id = "none", Label = "仅 BM25 · 不用向量模型", Kind = "none" },
            });
            return list;
        }

        int FindEmbedSelection()
        {
            var active = _cfg.Embed.ActiveProfile;
            if (active == null) return _embedOptions.FindIndex(o => o.Action == "none");
            if (active.Kind == "none") return _embedOptions.FindIndex(o => o.Action == "none");
            for (int i = 0; i < _embedOptions.Count; i++)
            {
                var o = _embedOptions[i];
                if (o.Action == "select" && o.Profile != null && o.Profile.Id == active.Id) return i;
                if (o.Action == "ext" && active.Kind == "onnx" && string.Equals(o.Dir, active.Dir, StringComparison.OrdinalIgnoreCase)) return i;
                if (o.Action == "ollama" && active.Kind == "ollama" && o.OllamaModel == active.Model) return i;
            }
            return _embedOptions.Count > 0 ? 0 : -1;
        }

        List<ModelOption> BuildChatOptions()
        {
            var list = new List<ModelOption>();
            foreach (var p in _cfg.Chat.Profiles)
            {
                list.Add(new ModelOption
                {
                    Text = string.IsNullOrEmpty(p.Label) ? (p.Kind == "none" ? "不生成 · 只返回检索片段" : $"{p.Kind} · {p.Model}") : p.Label,
                    Action = "select",
                    Profile = p,
                });
            }
            foreach (var m in _discovered.OllamaModels.Where(m => !IsEmbedModelName(m)))
            {
                if (_cfg.Chat.Profiles.Any(p => p.Kind == "ollama" && p.Model == m)) continue;
                list.Add(new ModelOption { Text = $"本机 Ollama · {m}", Action = "ollama", OllamaModel = m });
            }
            list.Add(new ModelOption { Text = "＋ 添加 OpenAI 兼容问答接口…", Action = "add_openai" });
            return list;
        }

        int FindChatSelection()
        {
            var active = _cfg.Chat.ActiveProfile;
            if (active == null) return 0;
            for (int i = 0; i < _chatOptions.Count; i++)
            {
                var o = _chatOptions[i];
                if (o.Action == "select" && o.Profile != null && o.Profile.Id == active.Id) return i;
                if (o.Action == "ollama" && active.Kind == "ollama" && o.OllamaModel == active.Model) return i;
            }
            return 0;
        }

        ModelProfile EditingProfile()
        {
            return _editTarget == "chat" ? _cfg.Chat.ActiveProfile : _cfg.Embed.ActiveProfile;
        }

        void CommitFieldsToProfile()
        {
            var p = EditingProfile();
            if (p == null || !IsEditable(p.Kind)) return;
            if (BaseRow.Visibility == Visibility.Visible) p.Base = (BaseInput.Text ?? "").Trim();
            if (KeyRow.Visibility == Visibility.Visible) p.Key = (KeyInput.Text ?? "").Trim();
            if (ModelRow.Visibility == Visibility.Visible) p.Model = (ModelInput.Text ?? "").Trim();
        }

        void UpdateEditors()
        {
            var p = EditingProfile();
            if (p != null && IsEditable(p.Kind))
            {
                EditPanel.Visibility = Visibility.Visible;
                EditTitle.Text = (_editTarget == "chat" ? "编辑问答模型" : "编辑向量模型") + (p.Kind == "ollama" ? "（本机 Ollama）" : "（OpenAI 兼容接口）");
                BaseRow.Visibility = Visibility.Visible;
                KeyRow.Visibility = p.Kind == "openai" ? Visibility.Visible : Visibility.Collapsed;
                ModelRow.Visibility = Visibility.Visible;
                BaseInput.Text = p.Base ?? "";
                KeyInput.Text = p.Key ?? "";
                ModelInput.Text = p.Model ?? "";
                if (p.Kind == "ollama" && string.IsNullOrEmpty(p.Base)) BaseInput.Text = _discovered.OllamaBase;
            }
            else
            {
                EditPanel.Visibility = Visibility.Collapsed;
            }
        }

        void UpdateHint()
        {
            var parts = new List<string>();
            if (_discovered.OllamaOnline)
                parts.Add($"已检测到本机 Ollama（{_discovered.OllamaModels.Count} 个模型）");
            else
                parts.Add("未检测到本机 Ollama（装上并启动后这里会自动列出它的模型；不用它也完全没问题）");
            if (_discovered.External.Count > 0)
                parts.Add($"models 目录发现 {_discovered.External.Count} 个自备 ONNX 模型");
            parts.Add("内置模型随程序提供；OpenAI 兼容接口需联网并按服务商计费");
            ModelHint.Text = string.Join(" · ", parts);
        }

        async Task RefreshStatesAsync()
        {
            try
            {
                var st = await Api.StatusAsync();
                var rt = st.Runtime;
                EnvState.Text = $"{rt.Name} · {rt.Detail}" + (rt.Online ? "" : "（初始化失败）");
                var embed = st.Providers.Find(p => p.Kind == "embedding");
                var chat = st.Providers.Find(p => p.Kind == "chat");
                EmbedState.Text = (embed?.Label ?? "—")
                    + (st.EmbedDim > 0 ? $" · {st.EmbedDim} 维" : " · 关键词检索")
                    + (embed?.Base != null && embed.Base != "—" ? $" · {embed.Base}" : "");
                ChatState.Text = (chat?.Label ?? "—") + (string.IsNullOrEmpty(chat?.Note) ? "" : $" · {chat.Note}");
                IndexState.Text = st.IndexNote;
                try { IndexState.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(st.IndexMatched ? "#7FE0FF" : "#FFB86B")); } catch { }
                DataText.Text = st.DataDir;
                DbText.Text = st.IndexDir;
                var activeEp = LocalKb.Instance.GetModelConfig().Embed.ActiveProfile;
                RebuildBtn.IsEnabled = !_rebuildBusy && activeEp != null && activeEp.Kind != "none";
            }
            catch (Exception ex)
            {
                EnvState.Text = "知识库未就绪：" + ex.Message;
            }
        }

        async Task SyncShellAsync()
        {
            try
            {
                if (Window.GetWindow(this) is MainWindow mw) await mw.RefreshStatusAsync();
            }
            catch { }
        }

        // ── 模型下拉选择 ──
        async void OnEmbedComboChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loading) return;
            if (EmbedCombo.SelectedItem is not ModelOption opt) return;
            _loading = true;
            try
            {
                CommitFieldsToProfile();
                _editTarget = "embed";
                switch (opt.Action)
                {
                    case "select":
                        _cfg.Embed.Active = opt.Profile.Id;
                        break;
                    case "none":
                        {
                            var np = _cfg.Embed.Profiles.FirstOrDefault(p => p.Kind == "none");
                            if (np == null)
                            {
                                np = new ModelProfile { Id = "none", Label = "仅 BM25 · 不用向量模型", Kind = "none" };
                                _cfg.Embed.Profiles.Add(np);
                            }
                            _cfg.Embed.Active = np.Id;
                            break;
                        }
                    case "ext":
                        {
                            var ex = _discovered.External.FirstOrDefault(x => x.Dir == opt.Dir);
                            var name = Path.GetFileName(opt.Dir);
                            var p = _cfg.Embed.Profiles.FirstOrDefault(x => x.Kind == "onnx" && string.Equals(x.Dir, opt.Dir, StringComparison.OrdinalIgnoreCase));
                            if (p == null)
                            {
                                p = new ModelProfile
                                {
                                    Id = ModelConfigStore.NewId("onnx"),
                                    Label = $"本地 ONNX · {(ex?.Label ?? name)}",
                                    Kind = "onnx",
                                    Model = name,
                                    Dir = opt.Dir,
                                    Dim = opt.Dim,
                                    Pooling = opt.Pooling,
                                    QueryPrefix = opt.QueryPrefix ?? "",
                                };
                                _cfg.Embed.Profiles.Add(p);
                            }
                            else
                            {
                                p.Dim = opt.Dim;
                                p.Pooling = opt.Pooling;
                                p.QueryPrefix = opt.QueryPrefix ?? "";
                            }
                            _cfg.Embed.Active = p.Id;
                            break;
                        }
                    case "ollama":
                        {
                            var p = _cfg.Embed.Profiles.FirstOrDefault(x => x.Kind == "ollama" && x.Model == opt.OllamaModel);
                            if (p == null)
                            {
                                p = new ModelProfile
                                {
                                    Id = ModelConfigStore.NewId("ollama"),
                                    Label = $"本机 Ollama · {opt.OllamaModel}",
                                    Kind = "ollama",
                                    Base = _discovered.OllamaBase,
                                    Model = opt.OllamaModel,
                                };
                                _cfg.Embed.Profiles.Add(p);
                            }
                            _cfg.Embed.Active = p.Id;
                            break;
                        }
                    case "add_openai":
                        {
                            var p = new ModelProfile { Id = ModelConfigStore.NewId("openai"), Label = "OpenAI 兼容向量接口", Kind = "openai" };
                            _cfg.Embed.Profiles.Add(p);
                            _cfg.Embed.Active = p.Id;
                            break;
                        }
                }
                PopulateCombosLocked();
                UpdateEditors();
                UpdateHint();
            }
            finally { _loading = false; }
            await RefreshStatesAsync();
        }

        async void OnChatComboChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loading) return;
            if (ChatCombo.SelectedItem is not ModelOption opt) return;
            _loading = true;
            try
            {
                CommitFieldsToProfile();
                _editTarget = "chat";
                switch (opt.Action)
                {
                    case "select":
                        _cfg.Chat.Active = opt.Profile.Id;
                        break;
                    case "ollama":
                        {
                            var p = _cfg.Chat.Profiles.FirstOrDefault(x => x.Kind == "ollama" && x.Model == opt.OllamaModel);
                            if (p == null)
                            {
                                p = new ModelProfile
                                {
                                    Id = ModelConfigStore.NewId("ollama"),
                                    Label = $"本机 Ollama · {opt.OllamaModel}",
                                    Kind = "ollama",
                                    Base = _discovered.OllamaBase,
                                    Model = opt.OllamaModel,
                                };
                                _cfg.Chat.Profiles.Add(p);
                            }
                            _cfg.Chat.Active = p.Id;
                            break;
                        }
                    case "add_openai":
                        {
                            var p = new ModelProfile { Id = ModelConfigStore.NewId("openai"), Label = "OpenAI 兼容问答接口", Kind = "openai" };
                            _cfg.Chat.Profiles.Add(p);
                            _cfg.Chat.Active = p.Id;
                            break;
                        }
                }
                PopulateCombosLocked();
                UpdateEditors();
                UpdateHint();
            }
            finally { _loading = false; }
            await RefreshStatesAsync();
        }

        async void OnApplyClick(object sender, RoutedEventArgs e)
        {
            CommitFieldsToProfile();
            var ep = _cfg.Embed.ActiveProfile;
            var cp = _cfg.Chat.ActiveProfile;
            if (ep != null && ep.Kind == "openai" && (string.IsNullOrWhiteSpace(ep.Base) || string.IsNullOrWhiteSpace(ep.Model)))
            {
                ModelStatus.Text = "向量接口需要填写 Base URL 和模型名。";
                return;
            }
            if (cp != null && cp.Kind == "openai" && (string.IsNullOrWhiteSpace(cp.Base) || string.IsNullOrWhiteSpace(cp.Model)))
            {
                ModelStatus.Text = "问答接口需要填写 Base URL 和模型名。";
                return;
            }
            if (cp != null && cp.Kind == "ollama" && string.IsNullOrWhiteSpace(cp.Model))
            {
                ModelStatus.Text = "请填写 Ollama 的模型名（如 qwen3:4b）。";
                return;
            }
            ModelStatus.Text = "正在应用…";
            ApplyBtn.IsEnabled = false;
            try
            {
                var err = await Task.Run(() => LocalKb.Instance.ApplyModelConfig(_cfg));
                await RefreshStatesAsync();
                UpdateOcrStatus();
                await SyncShellAsync();
                if (!string.IsNullOrEmpty(err))
                {
                    ModelStatus.Text = "向量模型加载失败：" + err;
                    return;
                }
                var st = await Api.StatusAsync();
                var activeEp = _cfg.Embed.ActiveProfile;
                if (activeEp != null && activeEp.Kind != "none" && !st.IndexMatched)
                {
                    ModelStatus.Text = "已应用。向量模型与当前索引不一致，需要重建索引才能恢复语义检索（重建前先用 BM25 关键词检索兜底）。";
                    if (MessageBox.Show("向量模型已切换或修改，需要重建向量索引才能恢复语义检索。\n\n现在重建吗？", "重建向量索引",
                            MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                    {
                        await RebuildAsync();
                    }
                }
                else
                {
                    ModelStatus.Text = "已保存并应用。";
                }
            }
            catch (Exception ex)
            {
                ModelStatus.Text = "应用失败：" + ex.Message;
            }
            finally
            {
                ApplyBtn.IsEnabled = true;
            }
        }

        async void OnTestClick(object sender, RoutedEventArgs e)
        {
            CommitFieldsToProfile();
            var src = _cfg.Embed.ActiveProfile;
            if (src == null || src.Kind == "none")
            {
                ModelStatus.Text = "当前是「仅 BM25」，不需要测试向量模型。";
                return;
            }
            var p = new ModelProfile
            {
                Id = src.Id, Label = src.Label, Kind = src.Kind, Base = src.Base, Key = src.Key,
                Model = src.Model, Dir = src.Dir, Dim = src.Dim, Pooling = src.Pooling,
            };
            ModelStatus.Text = "正在测试当前向量模型…";
            TestBtn.IsEnabled = false;
            try
            {
                var dim = await Task.Run(() => LocalKb.Instance.TestEmbeddingAsync(p));
                ModelStatus.Text = dim > 0 ? $"向量模型可用 · 返回 {dim} 维向量。" : "没有返回向量。";
            }
            catch (Exception ex)
            {
                ModelStatus.Text = "测试失败：" + ex.Message;
            }
            finally
            {
                TestBtn.IsEnabled = true;
            }
        }

        // ── 重建索引 ──
        async void OnRebuildClick(object sender, RoutedEventArgs e)
        {
            await RebuildAsync();
        }

        async Task RebuildAsync()
        {
            if (_rebuildBusy) return;
            _rebuildBusy = true;
            RebuildBtn.IsEnabled = false;
            RebuildBar.Visibility = Visibility.Visible;
            RebuildBar.Value = 0;
            RebuildBar.Maximum = 1;
            RebuildText.Text = "准备重建向量索引…";
            var sw = Stopwatch.StartNew();
            try
            {
                var progress = new Progress<(int done, int total)>(p =>
                {
                    if (p.total > 0)
                    {
                        RebuildBar.Maximum = p.total;
                        RebuildBar.Value = Math.Min(p.done, p.total);
                        RebuildText.Text = $"正在计算向量：{p.done} / {p.total}（{sw.Elapsed.TotalSeconds:F0}s）";
                    }
                });
                await LocalKb.Instance.RebuildEmbeddingsAsync(progress);
                RebuildBar.Value = RebuildBar.Maximum;
                RebuildText.Text = $"向量索引重建完成 · 用时 {sw.Elapsed.TotalSeconds:F1}s";
                ModelStatus.Text = "向量索引已更新。";
            }
            catch (Exception ex)
            {
                RebuildText.Text = "重建失败：" + ex.Message;
                ModelStatus.Text = "重建失败：" + ex.Message;
            }
            finally
            {
                _rebuildBusy = false;
                await RefreshStatesAsync();
                await SyncShellAsync();
            }
        }

        // ── OCR 识别后端（本地 Windows OCR / 高精度 OCR 接口） ──
        bool _ocrLoading;

        void LoadOcrUi()
        {
            _ocrLoading = true;
            try
            {
                var o = LocalKb.Instance.GetOcrConfig();
                OcrModeCombo.SelectedIndex = o.UsesApi ? 1 : 0;
                OcrPresetCombo.SelectedIndex = 0;
                OcrBaseInput.Text = o.Base ?? "";
                OcrKeyInput.Text = o.Key ?? "";
                OcrModelInput.Text = o.Model ?? "";
                OcrApiPanel.Visibility = o.UsesApi ? Visibility.Visible : Visibility.Collapsed;
            }
            finally { _ocrLoading = false; }
            UpdateOcrStatus();
        }

        /// <summary>从文件页「识别接口设置…」跳转过来时，把 OCR 卡片滚动到可见位置并聚焦后端选择。</summary>
        public void FocusOcrCard()
        {
            Action bring = () =>
            {
                try
                {
                    // 把 OCR 卡片顶部对齐到设置页视口顶部，避免只露出卡片一角
                    var pos = OcrCard.TranslatePoint(new Point(0, 0), SettingsScroll);
                    double target = SettingsScroll.VerticalOffset + pos.Y - 8;
                    SettingsScroll.ScrollToVerticalOffset(Math.Max(0, target));
                }
                catch
                {
                    try { OcrCard.BringIntoView(); } catch { }
                }
            };
            Dispatcher.BeginInvoke(new Action(() =>
            {
                bring();
                // 页面 RefreshAsync 填充完配置后高度会变化，稍后再定位一次
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
                timer.Tick += (_, __) =>
                {
                    timer.Stop();
                    bring();
                    try { OcrModeCombo.Focus(); } catch { }
                };
                timer.Start();
            }), DispatcherPriority.Background);
        }

        static readonly (string Name, string Base)[] OcrPresets =
        {
            ("自定义 / 其他 OpenAI 兼容接口", ""),
            ("阿里云百炼 DashScope", "https://dashscope.aliyuncs.com/compatible-mode/v1"),
            ("硅基流动 SiliconFlow", "https://api.siliconflow.cn/v1"),
            ("智谱 BigModel", "https://open.bigmodel.cn/api/paas/v4"),
            ("本机 / 内网自建网关", "http://127.0.0.1:8000/v1"),
        };

        void OnOcrPresetChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_ocrLoading) return;
            int i = OcrPresetCombo.SelectedIndex;
            if (i <= 0 || i >= OcrPresets.Length) return;
            OcrBaseInput.Text = OcrPresets[i].Base;
            OcrBaseInput.Focus();
            OcrBaseInput.CaretIndex = OcrBaseInput.Text.Length;
        }

        void OnGotoChatModel(object sender, RoutedEventArgs e)
        {
            ModelCard.BringIntoView();
            ChatCombo.Focus();
            try { ChatCombo.IsDropDownOpen = true; } catch { }
        }

        void UpdateOcrStatus()
        {
            try
            {
                var c = Api.CapabilityAvailability();
                OcrStatus.Text = "当前 OCR 后端：" + c.OcrLabel + (c.OcrReady ? "" : "（导入时勾选「OCR 识别」会提示未就绪）")
                    + " · AI 图片识别：" + c.AiLabel;
                var chat = _cfg.Chat.ActiveProfile;
                var chatName = chat == null || chat.Kind == "none"
                    ? "当前未选择问答模型"
                    : $"当前问答模型：{(string.IsNullOrEmpty(chat.Label) ? chat.Model : chat.Label)}" +
                      (string.IsNullOrWhiteSpace(chat.Model) ? "" : $"（{chat.Model}）");
                AiVisionHint.Text = chatName + "。AI 图片识别复用「模型选择 → 问答模型」，需选择或添加支持图片输入的多模态模型（如 qwen-vl-max / gpt-4o 等 OpenAI 兼容视觉模型）；" +
                                    "当前状态：" + c.AiLabel + "。";
            }
            catch (Exception ex) { OcrStatus.Text = "读取状态失败：" + ex.Message; }
        }

        void OnOcrModeChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_ocrLoading) return;
            OcrApiPanel.Visibility = OcrModeCombo.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        }

        OcrConfig CurrentOcrConfigFromUi() => new OcrConfig
        {
            Mode = OcrModeCombo.SelectedIndex == 1 ? "api" : "local",
            Base = (OcrBaseInput.Text ?? "").Trim(),
            Key = (OcrKeyInput.Text ?? "").Trim(),
            Model = (OcrModelInput.Text ?? "").Trim(),
        };

        void OnOcrSaveClick(object sender, RoutedEventArgs e)
        {
            var cfg = CurrentOcrConfigFromUi();
            if (cfg.UsesApi)
            {
                if (string.IsNullOrWhiteSpace(cfg.Base) || string.IsNullOrWhiteSpace(cfg.Model))
                {
                    OcrStatus.Text = "高精度 OCR 接口需要填写 Base URL 和模型名。";
                    return;
                }
                if (!Uri.TryCreate(cfg.Base, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
                {
                    OcrStatus.Text = "Base URL 格式不对：需要以 http:// 或 https:// 开头的完整地址。";
                    return;
                }
            }
            try
            {
                LocalKb.Instance.ApplyOcrConfig(cfg);
                UpdateOcrStatus();
                OcrStatus.Text = "已保存并应用 · " + OcrStatus.Text;
            }
            catch (Exception ex)
            {
                OcrStatus.Text = "保存 OCR 设置失败：" + ex.Message;
            }
        }

        /// <summary>用 WPF 渲染一张白底黑字的测试图（纯内存 PNG），给「测试 OCR 后端」用。</summary>
        static byte[] BuildOcrSamplePng(string text)
        {
            var tb = new TextBlock
            {
                Text = text,
                FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
                FontSize = 40,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.Black,
                Background = Brushes.White,
                Padding = new Thickness(30, 20, 30, 20),
            };
            tb.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            tb.Arrange(new Rect(new Size(Math.Ceiling(tb.DesiredSize.Width), Math.Ceiling(tb.DesiredSize.Height))));
            tb.UpdateLayout();
            int w = Math.Max(2, (int)Math.Ceiling(tb.ActualWidth));
            int h = Math.Max(2, (int)Math.Ceiling(tb.ActualHeight));
            var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(tb);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using var ms = new MemoryStream();
            enc.Save(ms);
            return ms.ToArray();
        }

        async void OnOcrTestClick(object sender, RoutedEventArgs e)
        {
            var cfg = CurrentOcrConfigFromUi();
            if (cfg.UsesApi)
            {
                if (string.IsNullOrWhiteSpace(cfg.Base) || string.IsNullOrWhiteSpace(cfg.Model))
                {
                    OcrStatus.Text = "测试前请先填写 Base URL 和模型名。";
                    return;
                }
                if (!Uri.TryCreate(cfg.Base, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
                {
                    OcrStatus.Text = "Base URL 格式不对：需要以 http:// 或 https:// 开头的完整地址。";
                    return;
                }
            }
            OcrTestBtn.IsEnabled = false;
            OcrSaveBtn.IsEnabled = false;
            OcrStatus.Text = cfg.UsesApi ? "正在调用 OCR 接口测试（模型 " + cfg.Model + "）…" : "正在测试本地 Windows OCR（离线）…";
            try
            {
                byte[] png = BuildOcrSamplePng("OCR 识别测试 2026");
                IOcrEngine eng = cfg.UsesApi
                    ? new OcrApiEngine(cfg.Base, cfg.Key, cfg.Model)
                    : new WindowsOcrEngine();
                var r = await eng.RecognizeAsync(new OcrRequest { Data = png, Mime = "image/png", Language = "zh+en" }, null, CancellationToken.None);
                if (r == null || !r.Ok)
                {
                    OcrStatus.Text = "测试失败：" + (r?.Error ?? "没有返回结果");
                    return;
                }
                var txt = string.Join(" ", (r.Blocks ?? new List<ContentBlock>()).Select(b => (b.Text ?? "").Trim()).Where(t => t.Length > 0)).Trim();
                if (txt.Length == 0) { OcrStatus.Text = "测试未识别出文字：后端可用但没返回内容，请检查模型是否支持图片输入。"; return; }
                OcrStatus.Text = "测试通过（" + (cfg.UsesApi ? "高精度 OCR 接口" : "本地 Windows OCR") + "）：识别出「" + (txt.Length > 60 ? txt.Substring(0, 60) + "…" : txt) + "」"
                    + (cfg.UsesApi ? "。点「保存 OCR 设置」后导入即生效。" : "");
            }
            catch (Exception ex)
            {
                OcrStatus.Text = "测试失败：" + ex.Message;
            }
            finally
            {
                OcrTestBtn.IsEnabled = true;
                OcrSaveBtn.IsEnabled = true;
            }
        }

        // ── 系统集成：托盘 · 开机自启 · 桌面快捷方式 ──
        bool _sysLoading;

        void RefreshSystemUi()
        {
            _sysLoading = true;
            try
            {
                AutoStartToggle.IsChecked = SystemIntegration.IsAutoStartEnabled();
                TrayCloseToggle.IsChecked = SystemIntegration.CloseToTrayEnabled;
            }
            finally { _sysLoading = false; }
            UpdateAutoStartHint();
            UpdateShortcutState();
            SystemHint.Text = App.Tray != null
                ? "托盘图标已启用（在任务栏右下角，点开小箭头可见；左键打开主窗口）"
                : "托盘图标未启用，主窗口关闭即退出";
        }

        void UpdateAutoStartHint()
        {
            if (!SystemIntegration.IsAutoStartEnabled())
            {
                AutoStartHint.Text = "当前状态：未开启";
                return;
            }
            var cmd = SystemIntegration.AutoStartCommandValue;
            AutoStartHint.Text = SystemIntegration.AutoStartMatchesCurrentExe()
                ? $"当前状态：已开启（{cmd}）"
                : $"当前状态：启动项指向旧位置（{cmd}），请关一次再打开开关以重新登记当前程序路径";
        }

        void UpdateShortcutState()
        {
            if (SystemIntegration.ShortcutExists)
            {
                ShortcutState.Text = "已在桌面创建：" + SystemIntegration.DesktopShortcutPath;
                ShortcutBtn.Content = "重新创建";
            }
            else
            {
                ShortcutState.Text = "尚未创建（目标：" + SystemIntegration.ExePath + "）";
                ShortcutBtn.Content = "创建桌面快捷方式";
            }
        }

        void OnAutoStartToggleClick(object sender, RoutedEventArgs e)
        {
            if (_sysLoading) return;
            bool on = AutoStartToggle.IsChecked == true;
            if (!SystemIntegration.TrySetAutoStart(on, out var err))
            {
                AutoStartToggle.IsChecked = !on;
                SystemHint.Text = "设置开机自启失败：" + err;
                MessageBox.Show(err, "开机自启", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            UpdateAutoStartHint();
            SystemHint.Text = on ? "已开启开机自启：下次登录 Windows 会直接收进托盘启动" : "已关闭开机自启";
        }

        void OnTrayCloseToggleClick(object sender, RoutedEventArgs e)
        {
            if (_sysLoading) return;
            bool on = TrayCloseToggle.IsChecked == true;
            SystemIntegration.CloseToTrayEnabled = on;
            SystemHint.Text = on
                ? "已开启：关闭主窗口时收进托盘；右键托盘图标 →「退出工作台」才能真正退出"
                : "已关闭：点主窗口 ✕ 将直接退出整个程序（悬浮便签、本地接口、知识库监控一并停止）";
        }

        void OnCreateShortcutClick(object sender, RoutedEventArgs e)
        {
            if (SystemIntegration.TryCreateDesktopShortcut(out var err))
            {
                UpdateShortcutState();
                SystemHint.Text = "已在桌面创建快捷方式「本地 AI 工作台」，双击即可启动";
            }
            else
            {
                SystemHint.Text = "创建桌面快捷方式失败：" + err;
                MessageBox.Show(err, "桌面快捷方式", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        // ── 悬浮窗 & 目录 ──
        void OnStickyToggleClick(object sender, RoutedEventArgs e)
        {
            if (_init) return;
            try
            {
                App.SetSticky(StickyToggle.IsChecked == true);
                StickyHint.Text = App.StickyVisible
                    ? "当前状态：悬浮便签已显示"
                    : "当前状态：悬浮便签已隐藏（打开上面的开关即可显示）";
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "桌面悬浮窗");
            }
        }

        static void OpenDir(string path)
        {
            try
            {
                Directory.CreateDirectory(path);
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + path + "\"") { UseShellExecute = true });
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "打开目录"); }
        }

        void OpenDataDir(object s, RoutedEventArgs e) => OpenDir(Paths.DataDir);
        void OpenModelsDir(object s, RoutedEventArgs e) => OpenDir(Paths.ModelsDir);
    }
}
