using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Threading.Channels;
using BLite.Bson;
using BLite.Core;
using BLite.Core.Collections;
using BLite.Core.Query;

namespace CodeBuddyDesk;

/// <summary>一条按会话保存的设置。会话键用项目目录，同一目录下的所有对话共用。</summary>
[Table("session_settings")]
public sealed class SessionSettingRecord
{
    [Key]
    public ObjectId Id { get; set; }

    /// <summary>会话键，形如 <c>cwd:f:\project</c>。</summary>
    public string SessionKey { get; set; } = "";

    /// <summary>设置键，例如 <c>autoContinue</c>。</summary>
    public string Key { get; set; } = "";

    /// <summary>设置值。当前只存布尔开关，后续可扩展类型。</summary>
    public bool Value { get; set; }

    public DateTime UpdatedAt { get; set; }
}

/// <summary>调试用聊天日志：每个 session + chat 只保留最近若干条。</summary>
[Table("chat_logs")]
public sealed class ChatLogRecord
{
    [Key]
    public ObjectId Id { get; set; }

    public string SessionKey { get; set; } = "";

    public string ChatId { get; set; } = "";

    public DateTime At { get; set; }

    public string Text { get; set; } = "";
}

/// <summary>会话设置表与调试日志表。BLite 的上下文必须是顶层 partial 类。</summary>
public partial class SessionSettingsContext : DocumentDbContext
{
    public DocumentCollection<ObjectId, SessionSettingRecord> Settings { get; set; } = null!;

    public DocumentCollection<ObjectId, ChatLogRecord> ChatLogs { get; set; } = null!;

    public SessionSettingsContext(string path) : base(path) { }
}

/// <summary>会话设置键。需要新增按会话的开关时，在这里加常量即可。</summary>
internal static class SessionSettingKeys
{
    public const string AutoContinue = "autoContinue";
}

internal sealed record ChatLogEntry(string SessionKey, string ChatId, string Text, DateTime At);

/// <summary>
/// 根据 IDE 实例生成稳定的会话键。优先用项目目录（cwd），这样 IDE 重启、pid 变化后设置仍然有效；
/// 没有 cwd 时退回 pid。同一目录视为一个会话，该会话下的所有对话共用同一份设置。
/// </summary>
internal static class SessionKeys
{
    public static string For(IdeInstance instance) => For(instance.Cwd, instance.Pid);

    public static string For(InstanceSnapshot instance) => For(instance.Cwd, instance.Pid);

    public static string For(string? cwd, int pid)
    {
        if (!string.IsNullOrWhiteSpace(cwd))
        {
            try
            {
                var full = Path.GetFullPath(cwd.Trim()).TrimEnd('\\', '/');
                return "cwd:" + full.ToLowerInvariant();
            }
            catch (Exception)
            {
                return "cwd:" + cwd.Trim().ToLowerInvariant();
            }
        }

        return "pid:" + pid;
    }
}

/// <summary>
/// 会话设置、调试日志的读写封装。日志先进入有界 Channel，后台线程定时批量写 BLite 并清理旧记录；
/// 数据库不可用时退回内存缓存，保证设置界面和自动继续不会因此崩掉。
/// </summary>
internal sealed class SessionSettingsStore : IDisposable
{
    private const int LogBatchSize = 256;
    private const int LogFlushIntervalMs = 1000;
    private const int LogQueueCapacity = 5000;

    private readonly string _path;
    private readonly Dictionary<string, bool> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Channel<ChatLogEntry> _chatLogQueue = Channel.CreateBounded<ChatLogEntry>(
        new BoundedChannelOptions(LogQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

    private SessionSettingsContext? _db;
    private CancellationTokenSource? _logCts;
    private Task? _logWorker;
    private int _chatLogEnabled;
    private bool _failedOnce;
    private bool _disposed;

    public SessionSettingsStore(string stateDirectory)
    {
        _path = Path.Combine(stateDirectory, "session-settings.blite");
    }

    /// <summary>每个 session + chat 保留多少条日志；不要求绝对精确，清理由后台线程批量做。</summary>
    public int ChatLogKeepPerChat { get; init; } = 1000;

    /// <summary>前端开关：关闭时连 Channel 都不进。</summary>
    public bool ChatLogEnabled
    {
        get => Volatile.Read(ref _chatLogEnabled) != 0;
        set => Volatile.Write(ref _chatLogEnabled, value ? 1 : 0);
    }

    private SessionSettingsContext Db => _db ??= new SessionSettingsContext(_path);

    /// <summary>读缓存；没有显式设置过时返回调用方给的默认值。</summary>
    public bool GetBool(string sessionKey, string key, bool fallback) =>
        _values.TryGetValue(Slot(sessionKey, key), out var value) ? value : fallback;

    public async Task LoadAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);

        try
        {
            var records = await Db.Settings.AsQueryable().ToListAsync(CancellationToken.None).ConfigureAwait(false);

            foreach (var record in records)
            {
                if (string.IsNullOrWhiteSpace(record.SessionKey) || string.IsNullOrWhiteSpace(record.Key)) continue;
                _values[Slot(record.SessionKey, record.Key)] = record.Value;
            }
        }
        catch (Exception error)
        {
            FailOnce(error, "读取会话设置失败");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SetBoolAsync(string sessionKey, string key, bool value)
    {
        _values[Slot(sessionKey, key)] = value;

        await _gate.WaitAsync().ConfigureAwait(false);

        try
        {
            var record = await Db.Settings.AsQueryable()
                .FirstOrDefaultAsync(r => r.SessionKey == sessionKey && r.Key == key, CancellationToken.None)
                .ConfigureAwait(false);

            if (record is null)
            {
                await Db.Settings.InsertAsync(new SessionSettingRecord
                {
                    SessionKey = sessionKey,
                    Key = key,
                    Value = value,
                    UpdatedAt = DateTime.Now
                }).ConfigureAwait(false);
            }
            else
            {
                record.Value = value;
                record.UpdatedAt = DateTime.Now;
                await Db.Settings.UpdateAsync(record).ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            FailOnce(error, "保存会话设置失败");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>前端消息入口：开关关闭时直接丢弃，不阻塞调用方。</summary>
    public void EnqueueChatLog(string sessionKey, string chatId, string text)
    {
        if (!ChatLogEnabled) return;
        if (string.IsNullOrWhiteSpace(sessionKey) || string.IsNullOrWhiteSpace(chatId)) return;

        _chatLogQueue.Writer.TryWrite(new ChatLogEntry(sessionKey, chatId, text, DateTime.Now));
    }

    public void StartChatLogWorker()
    {
        if (_logWorker is not null) return;

        _logCts = new CancellationTokenSource();
        _logWorker = Task.Run(() => ChatLogLoopAsync(_logCts.Token));
    }

    private async Task ChatLogLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(LogFlushIntervalMs, cancellationToken).ConfigureAwait(false);
                await FlushChatLogsAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // 关闭程序时的正常结束。
        }
        catch (Exception error)
        {
            FailOnce(error, "聊天调试日志后台写入失败");
        }
    }

    /// <summary>把队列里的一批日志写入 BLite，并按 session + chat 清理到上限。自检也可直接调用。</summary>
    public async Task FlushChatLogsAsync(CancellationToken cancellationToken = default)
    {
        var batch = new List<ChatLogEntry>(LogBatchSize);

        while (batch.Count < LogBatchSize && _chatLogQueue.Reader.TryRead(out var entry))
        {
            batch.Add(entry);
        }

        if (batch.Count == 0) return;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            foreach (var entry in batch)
            {
                await Db.ChatLogs.InsertAsync(new ChatLogRecord
                {
                    SessionKey = entry.SessionKey,
                    ChatId = entry.ChatId,
                    At = entry.At,
                    Text = entry.Text
                }).ConfigureAwait(false);
            }

            var groups = batch.Select(e => (e.SessionKey, e.ChatId)).Distinct();

            foreach (var (sessionKey, chatId) in groups)
            {
                await PruneChatLogsAsync(sessionKey, chatId, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            FailOnce(error, "写入聊天调试日志失败");
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task PruneChatLogsAsync(string sessionKey, string chatId, CancellationToken cancellationToken)
    {
        var records = await Db.ChatLogs.AsQueryable()
            .Where(r => r.SessionKey == sessionKey && r.ChatId == chatId)
            .OrderByDescending(r => r.At)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (records.Count <= ChatLogKeepPerChat) return;

        foreach (var old in records.Skip(ChatLogKeepPerChat))
        {
            await Db.ChatLogs.DeleteAsync(old.Id).ConfigureAwait(false);
        }
    }

    /// <summary>清空所有 session 的聊天日志，包括队列里还没写入的记录。</summary>
    public async Task<int> ClearChatLogsAsync()
    {
        while (_chatLogQueue.Reader.TryRead(out _)) { }

        await _gate.WaitAsync().ConfigureAwait(false);

        try
        {
            var records = await Db.ChatLogs.AsQueryable()
                .ToListAsync(CancellationToken.None)
                .ConfigureAwait(false);

            foreach (var record in records)
            {
                await Db.ChatLogs.DeleteAsync(record.Id).ConfigureAwait(false);
            }

            return records.Count;
        }
        catch (Exception error)
        {
            FailOnce(error, "清空聊天调试日志失败");
            return 0;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>界面用：读当前 BLite 里的调试日志总条数。</summary>
    public async Task<int> CountAllChatLogsAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);

        try
        {
            return await Db.ChatLogs.AsQueryable()
                .CountAsync(CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception error)
        {
            FailOnce(error, "统计聊天调试日志总数失败");
            return 0;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>自检/调试用：读某个 session + chat 当前保留了多少条日志。</summary>
    public async Task<int> CountChatLogsAsync(string sessionKey, string chatId)
    {
        await _gate.WaitAsync().ConfigureAwait(false);

        try
        {
            return await Db.ChatLogs.AsQueryable()
                .Where(r => r.SessionKey == sessionKey && r.ChatId == chatId)
                .CountAsync(CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception error)
        {
            FailOnce(error, "统计聊天调试日志失败");
            return 0;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>退出前把队列里剩下的日志全部写完，不等 1 秒定时。</summary>
    public async Task FlushAllChatLogsAsync(CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested && _chatLogQueue.Reader.Count > 0)
        {
            await FlushChatLogsAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { FlushAllChatLogsAsync().GetAwaiter().GetResult(); } catch (Exception) { }

        _logCts?.Cancel();

        try { _logWorker?.Wait(TimeSpan.FromSeconds(2)); } catch (Exception) { }

        _logCts?.Dispose();
        _db?.Dispose();
        _db = null;
        _gate.Dispose();
    }

    private static string Slot(string sessionKey, string key) => sessionKey + "\u001f" + key;

    private void FailOnce(Exception error, string context)
    {
        if (_failedOnce) return;
        _failedOnce = true;
        AppLog.Error("session-settings", error, context);
    }
}
