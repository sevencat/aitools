namespace CbRemote.Server;

/// <summary>
/// 远程审阅者写给 AI 的意见队列。下一次 UserPromptSubmit 或 Stop 时取走并注入回会话。
/// </summary>
public sealed class FeedbackQueue
{
    private readonly object _gate = new();
    private readonly Dictionary<string, List<string>> _queues = new(StringComparer.Ordinal);

    public int Count(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return 0;
        }

        lock (_gate)
        {
            return _queues.TryGetValue(sessionId, out var list) ? list.Count : 0;
        }
    }

    public void Enqueue(string sessionId, string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        lock (_gate)
        {
            if (!_queues.TryGetValue(sessionId, out var list))
            {
                list = new List<string>();
                _queues[sessionId] = list;
            }

            list.Add(text.Trim());
        }
    }

    public string? TryTake(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        lock (_gate)
        {
            if (!_queues.TryGetValue(sessionId, out var list) || list.Count == 0)
            {
                return null;
            }

            var text = string.Join("\n\n", list);
            list.Clear();
            return text;
        }
    }

    public Dictionary<string, int> Counts()
    {
        lock (_gate)
        {
            return _queues
                .Where(kv => kv.Value.Count > 0)
                .ToDictionary(kv => kv.Key, kv => kv.Value.Count);
        }
    }
}
