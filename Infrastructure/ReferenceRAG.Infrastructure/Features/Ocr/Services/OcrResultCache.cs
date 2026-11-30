using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ReferenceRAG.Core.Features.Ocr.Domain;

namespace ReferenceRAG.Core.Features.Ocr.Services;

/// <summary>
/// 幂等指纹结果缓存代理 (Caching Proxy Pattern)
/// Key = ImageContentSha256 + CanonicalOptionsSha256，带条目数上限、字节容量上限与 TTL 驱逐。
/// </summary>
public sealed class OcrResultCache
{
    private sealed class CacheNode
    {
        public required string Key { get; init; }
        public required OcrResult Result { get; init; }
        public required int ApproximateBytes { get; init; }
        public required DateTime ExpiresAtUtc { get; init; }
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, LinkedListNode<CacheNode>> _map = new(StringComparer.Ordinal);
    private readonly LinkedList<CacheNode> _lru = new();
    private readonly int _maxEntries;
    private readonly int _maxTotalBytes;
    private int _currentTotalBytes;

    public OcrResultCache(int maxEntries = 128, int maxTotalBytes = 32 * 1024 * 1024)
    {
        _maxEntries = Math.Max(8, maxEntries);
        _maxTotalBytes = Math.Max(1024 * 1024, maxTotalBytes);
    }

    public static string BuildKey(string imageSha256, OcrEffectiveOptions options)
    {
        var canonicalJson = JsonSerializer.Serialize(options);
        var optHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalJson)));
        return $"{imageSha256}:{optHash}";
    }

    public bool TryGet(string key, out OcrResult? result)
    {
        lock (_lock)
        {
            if (_map.TryGetValue(key, out var node))
            {
                if (node.Value.ExpiresAtUtc <= DateTime.UtcNow)
                {
                    RemoveNode(node);
                    result = null;
                    return false;
                }

                _lru.Remove(node);
                _lru.AddFirst(node);
                result = node.Value.Result with { CacheHit = true };
                return true;
            }

            result = null;
            return false;
        }
    }

    public void Set(string key, OcrResult result, TimeSpan ttl)
    {
        if (!result.IsSuccess || ttl <= TimeSpan.Zero) return;

        int approxBytes = Math.Max(256, (result.FullText?.Length ?? 0) * 2 + result.Lines.Count * 160);
        if (approxBytes > _maxTotalBytes / 2) return;

        var entry = new CacheNode
        {
            Key = key,
            Result = result with { CacheHit = false },
            ApproximateBytes = approxBytes,
            ExpiresAtUtc = DateTime.UtcNow.Add(ttl)
        };

        lock (_lock)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                RemoveNode(existing);
            }

            var node = new LinkedListNode<CacheNode>(entry);
            _lru.AddFirst(node);
            _map[key] = node;
            _currentTotalBytes += approxBytes;

            while (_map.Count > _maxEntries || _currentTotalBytes > _maxTotalBytes)
            {
                if (_lru.Last == null) break;
                RemoveNode(_lru.Last);
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _map.Clear();
            _lru.Clear();
            _currentTotalBytes = 0;
        }
    }

    private void RemoveNode(LinkedListNode<CacheNode> node)
    {
        _lru.Remove(node);
        _map.Remove(node.Value.Key);
        _currentTotalBytes = Math.Max(0, _currentTotalBytes - node.Value.ApproximateBytes);
    }
}
