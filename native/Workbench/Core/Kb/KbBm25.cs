using System;
using System.Collections.Generic;
using System.Linq;

namespace Workbench
{
    public sealed class KbChunk
    {
        public long Id { get; set; }
        public string DocId { get; set; } = "";
        public int ChunkIndex { get; set; }
        public string Text { get; set; } = "";
    }

    /// <summary>内存 BM25（中文二元字组 + 英文单词），不用 jieba / FTS5。</summary>
    public sealed class KbBm25
    {
        readonly List<KbChunk> _chunks;
        readonly Dictionary<string, List<(int pos, int tf)>> _postings;
        readonly int[] _docLen;
        readonly double _avgLen;

        KbBm25(List<KbChunk> chunks, Dictionary<string, List<(int pos, int tf)>> postings, int[] docLen, double avgLen)
        {
            _chunks = chunks;
            _postings = postings;
            _docLen = docLen;
            _avgLen = avgLen <= 0 ? 1 : avgLen;
        }

        public static KbBm25 Build(List<KbChunk> chunks)
        {
            var postings = new Dictionary<string, List<(int, int)>>(StringComparer.Ordinal);
            var docLen = new int[chunks.Count];
            long total = 0;
            for (int i = 0; i < chunks.Count; i++)
            {
                var tokens = KbTokenizer.Tokenize(chunks[i].Text);
                docLen[i] = tokens.Count;
                total += tokens.Count;
                if (tokens.Count == 0) continue;
                var counts = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var t in tokens)
                {
                    counts.TryGetValue(t, out int c);
                    counts[t] = c + 1;
                }
                foreach (var kv in counts)
                {
                    if (!postings.TryGetValue(kv.Key, out var list))
                    {
                        list = new List<(int, int)>();
                        postings[kv.Key] = list;
                    }
                    list.Add((i, kv.Value));
                }
            }
            double avg = chunks.Count > 0 ? (double)total / chunks.Count : 0;
            return new KbBm25(chunks, postings, docLen, avg);
        }

        public int Count => _chunks.Count;

        /// <summary>返回 (chunk 下标, BM25 分数) 前 topK。</summary>
        public List<(int pos, double score)> Search(IReadOnlyList<string> queryTokens, int topK)
        {
            if (queryTokens == null || queryTokens.Count == 0 || _chunks.Count == 0) return new List<(int, double)>();
            int n = _chunks.Count;
            var scores = new double[n];
            var qset = new HashSet<string>(StringComparer.Ordinal);
            const double k1 = 1.5, b = 0.75;
            foreach (var term in queryTokens)
            {
                if (!qset.Add(term)) continue;
                if (!_postings.TryGetValue(term, out var list) || list.Count == 0) continue;
                double idf = Math.Log(1.0 + (n - list.Count + 0.5) / (list.Count + 0.5));
                if (idf <= 0) continue;
                foreach (var (pos, tf) in list)
                {
                    double denom = tf + k1 * (1.0 - b + b * _docLen[pos] / _avgLen);
                    scores[pos] += idf * (tf * (k1 + 1.0)) / denom;
                }
            }
            var res = new List<(int pos, double score)>();
            for (int i = 0; i < n; i++)
                if (scores[i] > 0) res.Add((i, scores[i]));
            res.Sort((a, c) => c.score != a.score ? c.score.CompareTo(a.score) : a.pos.CompareTo(c.pos));
            if (res.Count > topK) res.RemoveRange(topK, res.Count - topK);
            return res;
        }
    }
}
