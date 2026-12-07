using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NLog;
using NLog.Config;
using NLog.Targets;

namespace CodeBuddyDesk;

/// <summary>
/// 消息抓包日志：把从 IDE 收到的每条消息原样落到本地文件，方便核对
/// 「界面上显示的一行」到底是从哪段原始字段来的。
///
/// 之所以要这个：工具调用的摘要完全依赖 ACP 的 <c>tool.name</c> / <c>title</c> / <c>args</c>，
/// 而这几样在不同工具、不同版本里写法并不统一。没有原始记录时，一旦显示歪了就只能靠猜。
///
/// 输出：exe 同目录的 <c>messages.log</c>，一条消息一行 JSON（便于 grep，也便于贴给人看），
/// 按天归档、保留 7 份。用 NLog 是因为这些滚动/保留策略它现成就有，不必自己写。
/// </summary>
internal static class MessageLog
{
    private const int MaxRawChars = 8000;

    private static readonly object Gate = new();
    private static Logger? _log;
    private static bool _failed;

    /// <summary>
    /// 每个 messageId 上次写入的内容指纹。流式输出时同一条消息会被推几十次，
    /// 不去重的话日志会被同一条内容刷满（实测 66 条消息写了近 600 行）。
    /// </summary>
    private static readonly Dictionary<string, int> LastSeen = new(StringComparer.Ordinal);

    /// <summary>启动时调用一次；重复调用无副作用。</summary>
    public static void Init()
    {
        lock (Gate)
        {
            if (_log is not null || _failed) return;

            try
            {
                var config = new LoggingConfiguration();

                var file = new FileTarget("messages")
                {
                    FileName = Path.Combine(AppPaths.StateDirectory, "messages.log"),

                    // 一条一行：时间 + 已序列化好的 JSON。不加任何前缀，方便直接喂给 jq。
                    Layout = "${longdate} ${message}",

                    // NLog 6 用 ArchiveSuffixFormat 指定归档名，ArchiveNumbering 已废弃。
                    ArchiveEvery = FileArchivePeriod.Day,
                    ArchiveSuffixFormat = ".{0:yyyyMMdd}",
                    MaxArchiveFiles = 7,
                    KeepFileOpen = true,
                    Encoding = Encoding.UTF8
                };

                config.AddRule(LogLevel.Trace, LogLevel.Fatal, file);

                LogManager.Configuration = config;
                _log = LogManager.GetLogger("messages");

                AppLog.Info("messages", "消息抓包日志已启用：" + file.FileName);
            }
            catch (Exception error)
            {
                // 日志本身不能影响主程序：初始化失败就彻底关掉，别每次写都抛。
                _failed = true;
                AppLog.Error("messages", error, "消息抓包日志初始化失败，已停用");
            }
        }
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
        var log = _log;
        if (log is null) return;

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

            log.Info(payload.ToJsonString(Compact));
        }
        catch (Exception)
        {
            // 抓包失败不该影响消息处理。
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

    /// <summary>自检用：日志文件路径。</summary>
    public static string FilePath => Path.Combine(AppPaths.StateDirectory, "messages.log");

    /// <summary>自检用：强制把缓冲写到磁盘。</summary>
    public static void Flush()
    {
        try { LogManager.Flush(); } catch (Exception) { }
    }
}
