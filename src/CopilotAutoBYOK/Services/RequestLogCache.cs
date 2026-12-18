using System.Text;

namespace copilot_auto_byok.Services;

/// <summary>
/// 进程内的请求/响应正文滚动缓存。只用于日志页“查看详情”，不落库，
/// 服务重启后自动清空。容量固定为 20 条，单条最多 1MB。
/// </summary>
public class RequestLogCache : IRequestLogCache
{
    private const int MaxEntries = 20;
    private const int MaxBodyBytes = 1024 * 1024;

    private readonly object _lock = new();
    private readonly LinkedList<CachedRequestLog> _entries = new();
    private readonly Dictionary<string, LinkedListNode<CachedRequestLog>> _index = new(StringComparer.Ordinal);

    public void Add(
        string id,
        DateTime timestamp,
        string? requestBody,
        string? responseBody,
        bool isStreaming,
        int statusCode,
        bool isSuccess)
    {
        if (string.IsNullOrWhiteSpace(id))
            return;

        var (requestText, requestTruncated) = Truncate(requestBody);
        var (responseText, responseTruncated) = Truncate(responseBody);

        var entry = new CachedRequestLog
        {
            Id = id,
            Timestamp = timestamp,
            RequestBody = requestText,
            ResponseBody = responseText,
            RequestTruncated = requestTruncated,
            ResponseTruncated = responseTruncated,
            IsStreaming = isStreaming,
            StatusCode = statusCode,
            IsSuccess = isSuccess
        };

        lock (_lock)
        {
            if (_index.TryGetValue(id, out var existing))
            {
                _entries.Remove(existing);
                _index.Remove(id);
            }

            var node = _entries.AddFirst(entry);
            _index[id] = node;

            while (_entries.Count > MaxEntries)
            {
                var last = _entries.Last;
                if (last == null)
                    break;

                _entries.RemoveLast();
                _index.Remove(last.Value.Id);
            }
        }
    }

    public CachedRequestLog? Get(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;

        lock (_lock)
        {
            return _index.TryGetValue(id, out var node) ? node.Value : null;
        }
    }

    public bool Contains(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;

        lock (_lock)
        {
            return _index.ContainsKey(id);
        }
    }

    private static (string Text, bool Truncated) Truncate(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return ("", false);

        // 每个字符至少占 1 字节，超过 MaxBodyBytes 个字符时只需检查前缀，
        // 避免对超大请求/响应（例如带 base64 图片）做全量编码。
        var prefixLength = Math.Min(text.Length, MaxBodyBytes);
        var prefixByteCount = Encoding.UTF8.GetByteCount(text, 0, prefixLength);

        if (text.Length <= MaxBodyBytes && prefixByteCount <= MaxBodyBytes)
            return (text, false);

        var bytes = new byte[prefixByteCount];
        Encoding.UTF8.GetBytes(text, 0, prefixLength, bytes, 0);

        var length = Math.Min(prefixByteCount, MaxBodyBytes);

        // 不要把 UTF-8 多字节字符从中间截断。
        if (length < bytes.Length)
        {
            while (length > 0 && (bytes[length] & 0xC0) == 0x80)
                length--;
        }

        return (Encoding.UTF8.GetString(bytes, 0, length), true);
    }
}
