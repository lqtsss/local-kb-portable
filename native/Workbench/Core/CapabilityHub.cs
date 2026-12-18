using System;
using System.Collections.Generic;
using System.Linq;
using Workbench.Contracts;

namespace Workbench
{
    /// <summary>
    /// 能力注册表（进程内单例）。内置模块或 sidecar 模块启动后把实现了能力接口的对象注册到这里；
    /// 导入流程只问「有没有 OCR / ASR 能力、能不能处理这个扩展名」，不关心具体是谁提供的。
    /// </summary>
    public sealed class CapabilityHub : ICapabilityRegistry
    {
        public static CapabilityHub Instance { get; } = new();

        readonly object _gate = new();
        readonly List<(string ModuleId, string Id, object Impl)> _items = new();

        public bool HasOcr { get { lock (_gate) return _items.Any(x => x.Impl is IOcrEngine e && string.Equals(e.Category, OcrCategories.Ocr, StringComparison.OrdinalIgnoreCase)); } }
        public bool HasAiVision { get { lock (_gate) return _items.Any(x => x.Impl is IOcrEngine e && string.Equals(e.Category, OcrCategories.AiVision, StringComparison.OrdinalIgnoreCase)); } }
        public bool HasAsr { get { lock (_gate) return _items.Any(x => x.Impl is ITranscriber); } }
        public bool HasOcrCategory(string category) { lock (_gate) return _items.Any(x => x.Impl is IOcrEngine e && string.Equals(e.Category, category, StringComparison.OrdinalIgnoreCase)); }

        public void Register<T>(string moduleId, T capability) where T : class
        {
            if (capability == null) throw new ArgumentNullException(nameof(capability));
            var id = CapabilityIdOf(capability);
            lock (_gate)
            {
                _items.RemoveAll(x => x.Impl.GetType() == capability.GetType() &&
                                      string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase) &&
                                      string.Equals(x.ModuleId, moduleId ?? "", StringComparison.OrdinalIgnoreCase));
                _items.Add((moduleId ?? "", id, capability));
            }
        }

        public void Unregister<T>(string id) where T : class
        {
            if (string.IsNullOrEmpty(id)) return;
            lock (_gate)
            {
                _items.RemoveAll(x => x.Impl is T && string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
            }
        }

        public IReadOnlyList<T> All<T>() where T : class
        {
            lock (_gate) return _items.Select(x => x.Impl).OfType<T>().ToList();
        }

        public T Find<T>(string id) where T : class
        {
            if (string.IsNullOrEmpty(id)) return null;
            lock (_gate)
            {
                return _items
                    .Where(x => x.Impl is T)
                    .FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase)
                                      || string.Equals(x.ModuleId, id, StringComparison.OrdinalIgnoreCase))
                    .Impl as T;
            }
        }

        public IExtractor FindExtractor(string ext)
        {
            var e = NormExt(ext);
            return All<IExtractor>().FirstOrDefault(x => x.CanHandle(e));
        }

        public IOcrEngine FindOcr(string ext, string category = null)
        {
            var e = NormExt(ext);
            return All<IOcrEngine>().FirstOrDefault(x =>
                (category == null || string.Equals(x.Category, category, StringComparison.OrdinalIgnoreCase))
                && x.Supports(e));
        }

        public ITranscriber FindTranscriber(string ext)
        {
            var e = NormExt(ext);
            return All<ITranscriber>().FirstOrDefault(x => x.CanHandle(e));
        }

        static string NormExt(string ext) => (ext ?? "").Trim().TrimStart('.').ToLowerInvariant();

        static string CapabilityIdOf(object cap) => cap switch
        {
            IExtractor e => e.Id,
            IOcrEngine o => o.Id,
            ITranscriber t => t.Id,
            IEmbeddingProvider e => e.Key,
            IChatProvider c => c.Label,
            _ => "",
        };
    }
}
