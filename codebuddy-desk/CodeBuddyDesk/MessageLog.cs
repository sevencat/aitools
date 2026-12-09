using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeBuddyDesk;

/// <summary>
/// 消息抓包日志：把从 IDE 收到的每条消息原样落到本地文件，方便核对
/// 「界面上显示的一行」到底是从哪段原始字段来的。
///
/// 之所以要这个：工具调用的摘要完全依赖 ACP 的 <c>tool.name</c> / <c>title</c> / <c>args</c>，
/// 而这几样在不同工具、不同版本里写法并不统一。没有原始记录时，一旦显示歪了就只能靠猜。
///
/// 输出：exe 同目录的 <c>messages.log</c>，一条消息一行 JSON（便于 grep，也便于贴给人看），
/// 按天归档、保留 7 份。
///
/// 实现上刻意不用 NLog：之前那版走 NLog 的全局 <c>LogManager</c>，写入时会卡死
/// （attach 线程停在第一条消息上，整条会话渲染不出来）。这里就是最朴素的
/// <see cref="File.AppendAllText(string, string, Encoding)"/> + 锁，和 <see cref="AppLog"/> 一致。
/// 抓包是辅助功能，绝不能反过来影响主流程。
/// </summary>
internal static class MessageLog
{
    private const int MaxRawChars = 8000;

    /// <summary>单个文件超过这个大小就换成「带序号」的新文件，避免一个日志涨到几百兆。</summary>
    private const long MaxBytes = 32L * 1024 * 1024;

    /// <summary>保留多少天的归档。</summary>
    private const int KeepDays = 7;

    private static readonly object Gate = new();

    /// <summary>
    /// 每个 messageId 上次写入的内容指纹。流式输出时同一条消息会被推几十次，
    /// 不去重的话日志会被同一条内容刷满（实测 66 条消息写了近 600 行）。
    /// </summary>
    private static readonly Dictionary<string, int> LastSeen = new(StringComparer.Ordinal);

    private static bool _enabled;
    private static int _segment;

    /// <summary>启动时调用一次；重复调用无副作用。</summary>
    public static void Init()
    {
        _enabled = true;

        try
        {
            Prune();
        }
        catch (Exception)
        {
            // 清理旧归档失败不影响写入。
        }

        AppLog.Info("messages", "消息抓包日志已启用：" + FilePath);
    }

    /// <summary>
    /// 记一条收到的消息（流式更新时同一条会来很多次，每次都是当时的快照）。
    /// </summary>
    public static void Write(
        int pid,
        string conversationId,
        string messageId,
        string role,
        JsonNode? content,
        IReadOnlyList<MessagePart> parts,
        bool streaming)
    {
        if (!_enabled) return;

        try
        {
            // 内容没变就跳过：同一条消息的重复推送（含流式增量）不重复落盘。
            var key = $"{pid}|{conversationId}|{messageId}";
            var fingerprint = Hash(parts, content);

            lock (Gate)
            {
                if (LastSeen.TryGetValue(key, out var previous) && previous == fingerprint) return;

                // 简单封顶，避免长时间运行把字典撑大。
                if (LastSeen.Count > 4000) LastSeen.Clear();

                LastSeen[key] = fingerprint;
            }

            var payload = new JsonObject
            {
                ["pid"] = pid,
                ["conversationId"] = conversationId,
                ["messageId"] = messageId,
                ["role"] = role,
                ["streaming"] = streaming,
                ["parts"] = PartsToJson(parts),
                ["raw"] = RawToJson(content)
            };

            Append($"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} {payload.ToJsonString(Compact)}{Environment.NewLine}");
        }
        catch (Exception)
        {
            // 抓包失败不该影响消息处理。
        }
    }

    private static void Append(string line)
    {
        lock (Gate)
        {
            var path = FilePath;

            try
            {
                var info = new FileInfo(path);

                if (info.Exists && info.Length > MaxBytes)
                {
                    _segment++;
                }
            }
            catch (Exception)
            {
                // 拿不到大小就照样追加。
            }

            File.AppendAllText(path, line, Encoding.UTF8);
        }
    }

    /// <summary>当天的文件；同一天里写完一个就换下一个，避免单文件无限涨。</summary>
    public static string FilePath
    {
        get
        {
            var day = DateTimeOffset.Now.ToString("yyyyMMdd");
            var suffix = _segment == 0 ? "" : $".{_segment}";

            return Path.Combine(AppPaths.StateDirectory, $"messages-{day}{suffix}.log");
        }
    }

    /// <summary>自检用：强制把缓冲写到磁盘（现在是同步写，这里保留接口）。</summary>
    public static void Flush()
    {
    }

    /// <summary>删掉超过保留天数的归档。</summary>
    private static void Prune()
    {
        var directory = AppPaths.StateDirectory;
        if (!Directory.Exists(directory)) return;

        foreach (var file in Directory.EnumerateFiles(directory, "messages-*.log"))
        {
            try
            {
                if (DateTime.Now - File.GetLastWriteTime(file) > TimeSpan.FromDays(KeepDays))
                {
                    File.Delete(file);
                }
            }
            catch (Exception)
            {
                // 正被别的进程占着就跳过。
            }
        }
    }

    private static int Hash(IReadOnlyList<MessagePart> parts, JsonNode? content)
    {
        var hash = new HashCode();
        hash.Add(parts.Count);

        foreach (var part in parts)
        {
            hash.Add(part.Kind);
            hash.Add(part.Text);
        }

        // raw 只看长度与开头：完整哈希没必要，形状变了长度基本就会变。
        if (content is not null)
        {
            var raw = content.ToJsonString();
            hash.Add(raw.Length);
            hash.Add(raw.Length > 64 ? raw[..64] : raw);
        }

        return hash.ToHashCode();
    }

    private static readonly JsonSerializerOptions Compact = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static JsonArray PartsToJson(IReadOnlyList<MessagePart> parts)
    {
        var array = new JsonArray();

        foreach (var part in parts)
        {
            array.Add(new JsonObject
            {
                ["kind"] = part.Kind,
                ["text"] = part.Text
            });
        }

        return array;
    }

    /// <summary>
    /// 原始 content。太长就截断——工具参数里常常整段文件内容，不截会很快吃掉磁盘。
    /// </summary>
    private static JsonNode RawToJson(JsonNode? content)
    {
        if (content is null) return JsonValue.Create("");

        var text = content.ToJsonString(Compact);
        return text.Length <= MaxRawChars
            ? JsonValue.Create(text)
            : JsonValue.Create(text[..MaxRawChars] + $"…（已截断，共 {text.Length} 字符）");
    }
}
