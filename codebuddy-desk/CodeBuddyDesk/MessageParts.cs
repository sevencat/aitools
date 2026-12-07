using System.Text;
using System.Text.Json.Nodes;

namespace CodeBuddyDesk;

/// <summary>消息里的一个片段：正文、思考、或一次工具调用的摘要。</summary>
public sealed record MessagePart(string Kind, string Text)
{
    public const string KindText = "text";
    public const string KindThinking = "thinking";
    public const string KindTool = "tool";
}

/// <summary>
/// 把 ACP 的 content 拆成可读片段，并<b>丢弃无用信息</b>。
///
/// 原来的做法是把整条消息摊平成一个字符串、把工具参数原样倒出来，结果手机端满屏是
/// <c>file_path: … limit: 30 offset: 395</c> 这种噪音，还有 JSON 转义残留（<c>\u003C</c>）。
///
/// 现在的规则：
///   <list type="bullet">
///     <item>正文（text）原样保留；</item>
///     <item>思考（reasoning）只留一行「深度思考」，不展开正文；</item>
///     <item>工具调用压成一行摘要，例如「已读取 xxx.cs L565-594」「编辑 xxx.cs +34 -3」，参数一律不显示；</item>
///     <item>空片段直接丢掉。</item>
///   </list>
/// </summary>
public static class MessageParts
{
    /// <summary>路径显示的上限，超过就压成「头…文件名」。</summary>
    private const int MaxPath = 46;

    /// <summary>单行摘要里其它字段（搜索词、命令）的上限。</summary>
    private const int MaxDetail = 44;

    public static IReadOnlyList<MessagePart> Parse(JsonNode? content)
    {
        // 纯字符串：整条就是正文。
        if (content is JsonValue value)
        {
            var plain = value.TryGetValue<string>(out var text) ? text : "";
            return string.IsNullOrWhiteSpace(plain) ? [] : [new MessagePart(MessagePart.KindText, plain)];
        }

        if (content is not JsonArray parts) return [];

        var result = new List<MessagePart>(parts.Count);

        foreach (var part in parts)
        {
            if (part is not JsonObject block) continue;

            switch (block["type"]?.GetValue<string>())
            {
                case "text":
                    Add(result, MessagePart.KindText, block["text"]?.GetValue<string>());
                    break;

                case "reasoning":
                    // 只留标签：思考正文往往很长，摊开就把真正的进展挤没了。
                    if (!string.IsNullOrWhiteSpace(block["text"]?.GetValue<string>()))
                    {
                        result.Add(new MessagePart(MessagePart.KindThinking, "深度思考"));
                    }
                    break;

                case "tool-call" when block["tool"] is JsonObject tool:
                    Add(result, MessagePart.KindTool, DescribeTool(tool));
                    break;
            }
        }

        return result;
    }

    private static void Add(List<MessagePart> target, string kind, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        var clean = text.Trim();

        // 连续重复的同一行只留一条：「TaskCreate」「深度思考」这类常常连着来好几遍。
        if (target.Count > 0 && target[^1].Kind == kind && target[^1].Text == clean) return;

        target.Add(new MessagePart(kind, clean));
    }

    /// <summary>一次工具调用 → 一行摘要。认不出来的工具就只留名字，绝不倒参数。</summary>
    private static string DescribeTool(JsonObject tool)
    {
        var name = tool["name"]?.GetValue<string>() ?? tool["title"]?.GetValue<string>() ?? "tool";
        var args = tool["args"] as JsonObject ?? [];

        var line = name switch
        {
            "Read" or "read" => ReadLine(args),
            "Edit" or "edit" or "MultiEdit" => EditLine(args),
            "Write" or "write" => WriteLine(args),
            "Grep" or "grep" or "Search" => SearchLine("搜索", args),
            "Glob" or "glob" => SearchLine("查找", args),
            "PowerShell" or "Bash" or "Shell" or "RunCommand" => RunLine(args),
            "TaskOutput" => "等待任务 " + Detail(Text(args["task_id"])),
            "TaskCreate" => "新建任务",
            "TaskUpdate" => "更新任务",
            "TaskList" => "查看任务",
            "BrowserNavigate" => "打开 " + Detail(Text(args["url"])),
            "BrowserSnapshot" => "查看页面",
            "BrowserClick" => "点击元素",
            "BrowserType" => "输入文本",
            "BrowserFill" => "填写表单",
            "BrowserScroll" => "滚动页面",
            "BrowserConsole" => "读取控制台",
            "BrowserNetwork" => "查看网络",
            "BrowserTakeScreenshot" => "截图",
            "BrowserPressKey" => "按键",
            "BrowserHistory" => "页面前进/后退",
            "BrowserTabs" => "切换标签页",
            "BrowserSelectOption" => "选择选项",
            "BrowserDrag" => "拖拽元素",
            "BrowserPaste" => "粘贴文本",
            "WebFetch" => "抓取 " + Detail(Text(args["url"])),
            "ReadLints" => LintLine(args),
            "Skill" => "技能 " + Detail(Text(args["skill"])),
            _ => name
        };

        if (string.IsNullOrWhiteSpace(line)) line = name;

        // 失败的调用要显眼一点，别让人以为成功了。
        var status = tool["status"]?.GetValue<string>() ?? "";
        if (status is "failed" or "error" or "rejected") line += "（失败）";

        // 摘要必须是一行：路径或命令里若带换行，会把整个列表撑乱。
        return OneLine(line);
    }

    private static string OneLine(string text) =>
        string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()));

    private static string ReadLine(JsonObject args)
    {
        var path = ShortenPath(Text(args["file_path"]) is { Length: > 0 } p ? p : Text(args["path"]));
        if (path.Length == 0) return "已读取";

        var offset = Number(args["offset"]);
        var limit = Number(args["limit"]);

        // offset 是 1 起的起始行，limit 是行数：显示成 L565-594。
        if (offset is { } start && limit is { } count && count > 0)
        {
            return $"已读取 {path}  L{start}-{start + count - 1}";
        }

        return offset is { } only ? $"已读取 {path}  L{only}+" : $"已读取 {path}";
    }

    private static string EditLine(JsonObject args)
    {
        var path = ShortenPath(Text(args["file_path"]) is { Length: > 0 } p ? p : Text(args["path"]));
        if (path.Length == 0) return "编辑";

        var added = LineCount(Text(args["new_string"]));
        var removed = LineCount(Text(args["old_string"]));

        return added == 0 && removed == 0 ? $"编辑 {path}" : $"编辑 {path}  +{added} -{removed}";
    }

    private static string WriteLine(JsonObject args)
    {
        var path = ShortenPath(Text(args["file_path"]) is { Length: > 0 } p ? p : Text(args["path"]));
        if (path.Length == 0) return "写入";

        var added = LineCount(Text(args["content"]));
        return added == 0 ? $"写入 {path}" : $"写入 {path}  +{added}";
    }

    private static string SearchLine(string verb, JsonObject args)
    {
        var pattern = Detail(Text(args["pattern"]));
        var where = ShortenPath(Text(args["path"]));

        if (pattern.Length == 0) return where.Length == 0 ? verb : $"{verb} {where}";
        return where.Length == 0 ? $"{verb} {pattern}" : $"{verb} {pattern}  ({where})";
    }

    private static string RunLine(JsonObject args)
    {
        var command = Text(args["command"]);

        if (string.IsNullOrWhiteSpace(command) && args["command"] is JsonArray steps)
        {
            command = steps.Count > 0 ? steps[0]?.GetValue<string>() ?? "" : "";
        }

        // 多行命令只取第一行：完整脚本没有任何阅读价值。
        var first = command.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";

        if (first.Length == 0) return "运行命令";

        // 这个项目里的命令常带一串编码样板，截断后会只剩样板，把真正的命令挤掉。
        var meaningful = string.Join(';', first
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .SkipWhile(segment =>
                segment.Contains("OutputEncoding", StringComparison.OrdinalIgnoreCase)
                || segment.Contains("BD_OUTPUT_ENCODING", StringComparison.OrdinalIgnoreCase)
                || segment.StartsWith("chcp", StringComparison.OrdinalIgnoreCase)));

        if (meaningful.Length == 0) meaningful = first;

        return "运行 " + Detail(meaningful);
    }

    private static string LintLine(JsonObject args)
    {
        var path = ShortenPath(Text(args["path"]) is { Length: > 0 } p ? p : Text(args["file_path"]));
        return path.Length == 0 ? "检查诊断" : $"检查诊断 {path}";
    }

    private static string Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

    private static double? Number(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<double>(out var number)) return number;
        if (value.TryGetValue<int>(out var integer)) return integer;
        return null;
    }

    private static int LineCount(string? text) =>
        string.IsNullOrEmpty(text) ? 0 : text.Count(c => c == '\n') + 1;

    /// <summary>路径太长就压成「开头…文件名」，保留能认出是哪个文件的尾部。</summary>
    private static string ShortenPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";

        var trimmed = path.Trim().Replace('/', '\\');

        if (trimmed.Length <= MaxPath) return trimmed;

        var file = trimmed[(trimmed.LastIndexOf('\\') + 1)..];
        var head = MaxPath - file.Length - 2;

        return head > 4 ? $"{trimmed[..head]}…{file}" : "…" + file;
    }

    /// <summary>搜索词、命令之类：单行、去空白、超长截断。</summary>
    private static string Detail(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";

        var flat = string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()));
        return flat.Length <= MaxDetail ? flat : flat[..MaxDetail] + "…";
    }

    /// <summary>把片段摊平成纯文本（自检 dump 用；界面不再用这个）。</summary>
    public static string Flatten(IReadOnlyList<MessagePart> parts)
    {
        var builder = new StringBuilder();

        foreach (var part in parts)
        {
            if (builder.Length > 0) builder.Append('\n');
            builder.Append(part.Text);
        }

        return builder.ToString();
    }
}
