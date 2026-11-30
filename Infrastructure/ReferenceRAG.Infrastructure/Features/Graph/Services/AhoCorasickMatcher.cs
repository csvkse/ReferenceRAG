using System;
using System.Collections.Generic;

namespace ReferenceRAG.Infrastructure.Features.Graph.Services;

/// <summary>
/// 轻量级 Aho-Corasick 多模式自动机：单遍 O(N) 扫描文本完成多实体并发匹配（零子串堆分配）。
/// </summary>
public sealed class AhoCorasickMatcher
{
    private struct Node
    {
        public Dictionary<char, int>? Next;
        public int Fail;
        public int[]? Outputs;
    }

    private readonly List<Node> _nodes = new() { new Node { Fail = 0 } };
    private readonly int[] _patternLengths;

    public AhoCorasickMatcher(IReadOnlyList<string> patterns)
    {
        _patternLengths = new int[patterns.Count];
        for (int i = 0; i < patterns.Count; i++)
        {
            string p = patterns[i];
            if (string.IsNullOrEmpty(p)) continue;
            _patternLengths[i] = p.Length;
            int cur = 0;
            for (int cIdx = 0; cIdx < p.Length; cIdx++)
            {
                char ch = p[cIdx];
                var nextMap = _nodes[cur].Next;
                if (nextMap == null)
                {
                    nextMap = new Dictionary<char, int>(2);
                    var n = _nodes[cur];
                    n.Next = nextMap;
                    _nodes[cur] = n;
                }
                if (!nextMap.TryGetValue(ch, out int nxt))
                {
                    nxt = _nodes.Count;
                    _nodes.Add(new Node { Fail = 0 });
                    nextMap[ch] = nxt;
                }
                cur = nxt;
            }
            var endNode = _nodes[cur];
            endNode.Outputs = endNode.Outputs == null ? new[] { i } : AppendInt(endNode.Outputs, i);
            _nodes[cur] = endNode;
        }

        // BFS 构建失配指针并合并输出表
        var q = new Queue<int>();
        var rootNext = _nodes[0].Next;
        if (rootNext != null)
        {
            foreach (var kv in rootNext)
            {
                q.Enqueue(kv.Value);
            }
        }

        while (q.Count > 0)
        {
            int state = q.Dequeue();
            var children = _nodes[state].Next;
            if (children == null) continue;

            foreach (var kv in children)
            {
                char ch = kv.Key;
                int child = kv.Value;
                int f = _nodes[state].Fail;
                while (f != 0 && (_nodes[f].Next == null || !_nodes[f].Next!.ContainsKey(ch)))
                {
                    f = _nodes[f].Fail;
                }
                int failTarget = 0;
                if (_nodes[f].Next != null && _nodes[f].Next!.TryGetValue(ch, out int ft))
                {
                    failTarget = ft;
                }

                var childNode = _nodes[child];
                childNode.Fail = failTarget;
                var failOut = _nodes[failTarget].Outputs;
                if (failOut != null && failOut.Length > 0)
                {
                    childNode.Outputs = MergeOutputs(childNode.Outputs, failOut);
                }
                _nodes[child] = childNode;
                q.Enqueue(child);
            }
        }
    }

    public int PatternCount => _patternLengths.Length;

    public void Scan(ReadOnlySpan<char> text, Action<int, int> onMatch)
    {
        if (_patternLengths.Length == 0 || text.IsEmpty) return;

        int state = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            while (state != 0 && (_nodes[state].Next == null || !_nodes[state].Next!.ContainsKey(ch)))
            {
                state = _nodes[state].Fail;
            }
            if (_nodes[state].Next != null && _nodes[state].Next!.TryGetValue(ch, out int nxt))
            {
                state = nxt;
            }
            var outs = _nodes[state].Outputs;
            if (outs != null)
            {
                for (int k = 0; k < outs.Length; k++)
                {
                    int pid = outs[k];
                    onMatch(pid, i - _patternLengths[pid] + 1);
                }
            }
        }
    }

    /// <summary>
    /// 最长非重叠匹配扫描：若同一区间同时匹配短词与长词（如「慕容」与「慕容复」），仅保留最长实体。
    /// </summary>
    public void ScanLongest(
        ReadOnlySpan<char> text,
        List<(int Start, int Length, int Pid)> scratch,
        Action<int> onMatch)
    {
        if (_patternLengths.Length == 0 || text.IsEmpty) return;
        scratch.Clear();

        int state = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            while (state != 0 && (_nodes[state].Next == null || !_nodes[state].Next!.ContainsKey(ch)))
            {
                state = _nodes[state].Fail;
            }
            if (_nodes[state].Next != null && _nodes[state].Next!.TryGetValue(ch, out int nxt))
            {
                state = nxt;
            }
            var outs = _nodes[state].Outputs;
            if (outs != null)
            {
                for (int k = 0; k < outs.Length; k++)
                {
                    int pid = outs[k];
                    int len = _patternLengths[pid];
                    scratch.Add((i - len + 1, len, pid));
                }
            }
        }

        if (scratch.Count == 0) return;
        if (scratch.Count == 1)
        {
            onMatch(scratch[0].Pid);
            return;
        }

        scratch.Sort((a, b) =>
        {
            int c = a.Start.CompareTo(b.Start);
            return c != 0 ? c : b.Length.CompareTo(a.Length);
        });

        int lastEnd = -1;
        for (int i = 0; i < scratch.Count; i++)
        {
            var hit = scratch[i];
            if (hit.Start >= lastEnd)
            {
                onMatch(hit.Pid);
                lastEnd = hit.Start + hit.Length;
            }
        }
    }

    public List<(int PatternIndex, int Start, int End)> MatchLongestNonOverlapping(string text)
    {
        var results = new List<(int PatternIndex, int Start, int End)>();
        if (_patternLengths.Length == 0 || string.IsNullOrEmpty(text)) return results;
        var scratch = new List<(int Start, int Length, int Pid)>();
        Scan(text.AsSpan(), (pid, start) => scratch.Add((start, _patternLengths[pid], pid)));
        if (scratch.Count == 0) return results;
        scratch.Sort((a, b) =>
        {
            int c = a.Start.CompareTo(b.Start);
            return c != 0 ? c : b.Length.CompareTo(a.Length);
        });
        int lastEnd = -1;
        foreach (var hit in scratch)
        {
            if (hit.Start >= lastEnd)
            {
                results.Add((hit.Pid, hit.Start, hit.Start + hit.Length));
                lastEnd = hit.Start + hit.Length;
            }
        }
        return results;
    }

    private static int[] AppendInt(int[] arr, int val)
    {
        var res = new int[arr.Length + 1];
        Array.Copy(arr, res, arr.Length);
        res[arr.Length] = val;
        return res;
    }

    private static int[] MergeOutputs(int[]? a, int[] b)
    {
        if (a == null || a.Length == 0) return b;
        var res = new int[a.Length + b.Length];
        Array.Copy(a, res, a.Length);
        Array.Copy(b, 0, res, a.Length, b.Length);
        return res;
    }
}
