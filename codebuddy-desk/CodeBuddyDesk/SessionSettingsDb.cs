using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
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

/// <summary>会话设置表。BLite 的上下文必须是顶层 partial 类。</summary>
public partial class SessionSettingsContext : DocumentDbContext
{
    public DocumentCollection<ObjectId, SessionSettingRecord> Settings { get; set; } = null!;

    public SessionSettingsContext(string path) : base(path) { }
}

/// <summary>会话设置键。需要新增按会话的开关时，在这里加常量即可。</summary>
internal static class SessionSettingKeys
{
    public const string AutoContinue = "autoContinue";
}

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
/// 会话设置的读写封装。BLite 一个文件只允许一个进程打开，所以这里只在 DeskWindow 里持有一个实例；
/// 数据库不可用时退回内存缓存，保证设置界面和自动继续不会因此崩掉。
/// </summary>
internal sealed class SessionSettingsStore : IDisposable
{
    private readonly string _path;
    private readonly Dictionary<string, bool> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private SessionSettingsContext? _db;
    private bool _failedOnce;
    private bool _disposed;

    public SessionSettingsStore(string stateDirectory)
    {
        _path = Path.Combine(stateDirectory, "session-settings.blite");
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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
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
