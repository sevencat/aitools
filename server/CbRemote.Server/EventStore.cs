using System.Text.Json;

namespace CbRemote.Server;

/// <summary>
/// 会话与事件存储：内存环形缓冲 + data/events.ndjson 追加持久化，新事件通过 SSE 广播。
/// </summary>
public sealed class EventStore
{
    private readonly RemoteOptions _options;
    private readonly SseHub _hub;
    private readonly string _file;
    private readonly object _gate = new();
    private readonly Dictionary<string, SessionInfo> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<SessionEvent>> _events = new(StringComparer.Ordinal);
    private long _lastId;

    public EventStore(RemoteOptions options, SseHub hub)
    {
        _options = options;
        _hub = hub;
        _file = Path.Combine(options.ResolvedDataDir, "events.ndjson");
        Load();
    }

    public SessionInfo Touch(HookPayload payload, string? status = null)
    {
        var now = DateTimeOffset.UtcNow;
        var id = SessionIdOf(payload.SessionId);
        SessionInfo copy;

        lock (_gate)
        {
            if (!_sessions.TryGetValue(id, out var session))
            {
                session = new SessionInfo { Id = id, StartedAt = now };
                _sessions[id] = session;
            }

            if (!string.IsNullOrWhiteSpace(payload.Cwd))
            {
                session.Cwd = payload.Cwd;
            }

            if (!string.IsNullOrWhiteSpace(payload.TranscriptPath))
            {
                session.TranscriptPath = payload.TranscriptPath;
            }

            if (!string.IsNullOrWhiteSpace(payload.Client?.Host))
            {
                session.Host = payload.Client!.Host;
            }

            if (!string.IsNullOrWhiteSpace(payload.Client?.Platform))
            {
                session.Platform = payload.Client!.Platform;
            }

            if (!string.IsNullOrWhiteSpace(status))
            {
                session.Status = status!;
            }

            session.LastSeenAt = now;
            copy = session.Copy();
        }

        _hub.Broadcast("session", copy);
        return copy;
    }

    public SessionEvent Add(SessionEvent ev)
    {
        SessionInfo sessionCopy;

        lock (_gate)
        {
            if (ev.At == default)
            {
                ev.At = DateTimeOffset.UtcNow;
            }

            ev.Id = ++_lastId;
            if (string.IsNullOrWhiteSpace(ev.SessionId))
            {
                ev.SessionId = "local";
            }

            if (!_events.TryGetValue(ev.SessionId, out var list))
            {
                list = new List<SessionEvent>();
                _events[ev.SessionId] = list;
            }

            list.Add(ev);
            if (list.Count > _options.MaxEventsPerSession)
            {
                list.RemoveRange(0, list.Count - _options.MaxEventsPerSession);
            }

            if (!_sessions.TryGetValue(ev.SessionId, out var session))
            {
                session = new SessionInfo { Id = ev.SessionId, StartedAt = ev.At };
                _sessions[ev.SessionId] = session;
            }

            if (!string.IsNullOrWhiteSpace(ev.Cwd))
            {
                session.Cwd = ev.Cwd;
            }

            if (!string.IsNullOrWhiteSpace(ev.Host))
            {
                session.Host = ev.Host;
            }

            session.LastSeenAt = ev.At;
            session.EventCount++;
            if (!string.IsNullOrWhiteSpace(ev.Title))
            {
                session.LastSummary = ev.Title;
            }

            sessionCopy = session.Copy();
            Persist(ev);
        }

        _hub.Broadcast("event", ev);
        _hub.Broadcast("session", sessionCopy);
        return ev;
    }

    public SessionInfo? Session(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        lock (_gate)
        {
            return _sessions.TryGetValue(sessionId, out var session) ? session.Copy() : null;
        }
    }

    public IReadOnlyList<SessionInfo> Sessions()
    {
        lock (_gate)
        {
            return _sessions.Values
                .OrderByDescending(s => s.LastSeenAt)
                .Select(s => s.Copy())
                .ToArray();
        }
    }

    public IReadOnlyList<SessionEvent> Events(string? sessionId, int limit = 400)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return Array.Empty<SessionEvent>();
        }

        lock (_gate)
        {
            if (!_events.TryGetValue(sessionId, out var list) || list.Count == 0)
            {
                return Array.Empty<SessionEvent>();
            }

            return list.Skip(Math.Max(0, list.Count - Math.Max(1, limit))).ToArray();
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _sessions.Clear();
            _events.Clear();
            _lastId = 0;
            try
            {
                File.WriteAllText(_file, "");
            }
            catch
            {
                // 内存已清空即可。
            }
        }
    }

    private void Persist(SessionEvent ev)
    {
        try
        {
            File.AppendAllText(_file, JsonSerializer.Serialize(ev, JsonDefaults.Web) + "\n");
        }
        catch
        {
            // 持久化失败不影响实时推送。
        }
    }

    private void Load()
    {
        if (!File.Exists(_file))
        {
            return;
        }

        try
        {
            // 只回放最近的三万行，避免历史无限增长拖慢启动。
            foreach (var line in File.ReadLines(_file).TakeLast(30000))
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                SessionEvent? ev;
                try
                {
                    ev = JsonSerializer.Deserialize<SessionEvent>(line, JsonDefaults.Web);
                }
                catch
                {
                    continue;
                }

                if (ev is null)
                {
                    continue;
                }

                _lastId = Math.Max(_lastId, ev.Id);

                if (!_events.TryGetValue(ev.SessionId, out var list))
                {
                    list = new List<SessionEvent>();
                    _events[ev.SessionId] = list;
                }

                list.Add(ev);
                if (list.Count > _options.MaxEventsPerSession)
                {
                    list.RemoveRange(0, list.Count - _options.MaxEventsPerSession);
                }

                if (!_sessions.TryGetValue(ev.SessionId, out var session))
                {
                    session = new SessionInfo { Id = ev.SessionId, StartedAt = ev.At };
                    _sessions[ev.SessionId] = session;
                }

                if (!string.IsNullOrWhiteSpace(ev.Cwd))
                {
                    session.Cwd = ev.Cwd;
                }

                if (!string.IsNullOrWhiteSpace(ev.Host))
                {
                    session.Host = ev.Host;
                }

                if (ev.At > session.LastSeenAt)
                {
                    session.LastSeenAt = ev.At;
                }

                if (!string.IsNullOrWhiteSpace(ev.Title))
                {
                    session.LastSummary = ev.Title;
                }

                session.EventCount++;

                if (ev.Type == "session.end")
                {
                    session.Status = "ended";
                }
                else if (ev.Type is "session.start" or "prompt" or "tool.pre" or "tool.post" or "stop")
                {
                    session.Status = "active";
                }
            }
        }
        catch
        {
            // 损坏的历史文件不影响服务启动。
        }
    }

    private static string SessionIdOf(string? id)
        => string.IsNullOrWhiteSpace(id) ? "local" : id!.Trim();
}
