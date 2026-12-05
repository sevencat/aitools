using System.Collections.Concurrent;

namespace CbRemote.Server;

public sealed record FileSnapshot(bool Exists, string? Text, DateTimeOffset At);

/// <summary>
/// 在 PreToolUse 时保存文件内容，在 PostToolUse 时对比出真实改动，
/// 这样不依赖工具参数的具体键名也能给出可靠 diff。
/// </summary>
public sealed class SnapshotStore
{
    private readonly RemoteOptions _options;
    private readonly ConcurrentDictionary<string, FileSnapshot> _map = new(StringComparer.Ordinal);

    public SnapshotStore(RemoteOptions options)
    {
        _options = options;
    }

    public void Capture(string sessionId, string path)
    {
        try
        {
            var (exists, text) = ReadText(path, _options.SnapshotMaxBytes);
            _map[Key(sessionId, path)] = new FileSnapshot(exists, text, DateTimeOffset.UtcNow);
            Prune();
        }
        catch
        {
            // 路径异常时放弃快照，差异只是缺失，不影响工具执行。
        }
    }

    public bool TryTake(string sessionId, string path, out FileSnapshot snapshot)
    {
        if (_map.TryRemove(Key(sessionId, path), out var found))
        {
            snapshot = found;
            return true;
        }

        snapshot = new FileSnapshot(false, null, DateTimeOffset.UtcNow);
        return false;
    }

    /// <summary>读取文件文本；文件存在但读取失败或过大时 Text 为 null。</summary>
    public static (bool Exists, string? Text) ReadText(string path, int maxBytes)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return (false, null);
            }

            if (info.Length > maxBytes)
            {
                return (true, null);
            }

            try
            {
                return (true, File.ReadAllText(path));
            }
            catch
            {
                return (true, null);
            }
        }
        catch
        {
            return (false, null);
        }
    }

    private void Prune()
    {
        if (_map.Count <= 500)
        {
            return;
        }

        var expired = _map
            .Where(kv => DateTimeOffset.UtcNow - kv.Value.At > TimeSpan.FromMinutes(30))
            .Take(150)
            .Select(kv => kv.Key)
            .ToArray();

        foreach (var key in expired)
        {
            _map.TryRemove(key, out _);
        }
    }

    private static string Key(string sessionId, string path) => sessionId + "\u0000" + path;
}
