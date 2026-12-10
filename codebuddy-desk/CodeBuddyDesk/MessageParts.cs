using System.Text;
using System.Text.Json.Nodes;

namespace CodeBuddyDesk;

/// <summary>消息里的一个片段：正文、思考、一次工具调用的摘要，或一条报错。</summary>
public sealed record MessagePart(string Kind, string Text)
{
    public const string KindText = "text";
    public const string KindThinking = "thinking";
    public const string KindTool = "tool";

    /// <summary>报错（IDE 里那条「出错了 / 可重试」的提示）。</summary>
    public const string KindError = "error";

    /// <summary>
    /// 思考正文（深色小字，默认折叠）。
    ///
    /// 与 <see cref="KindThinking"/> 的区别：后者只是「深度思考」四个字的占位标签，
    /// 以前为了不让长思考把正文挤出屏幕，直接把 IDE 传来的 reasoning 全文丢掉了 ——
    /// 结果桌面端和手机端都看不到思考内容。现在改成保留正文、由界面决定怎么显示。
    /// </summary>
    public const string KindReasoning = "reasoning";

    /// <summary>
    /// 工具调用的 id（仅 <see cref="KindTool"/> 有值）。
    /// 审批卡片的 <c>requestId</c> 就是这个字段，靠它才能把「待审批 PowerShell」和真正要跑的命令对上。
    /// </summary>
    public string? Ref { get; init; }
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
///     <item>思考（reasoning）保留正文，标成 <see cref="MessagePart.KindReasoning"/>，由界面折叠显示；</item>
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
                    // 保留正文。IDE 每次都传了完整 reasoning（实测 15142 个块全部带 text，
                    // 中位 95 字符、最长 3400+），以前为了「别把正文挤出屏幕」直接丢掉了 ——
                    // 结果桌面端和手机端都只剩「深度思考」四个字。
                    // 现在交给界面折叠显示：能不丢信息，也不占屏幕。
                    var reasoning = block["text"]?.GetValue<string>();

                    if (!string.IsNullOrWhiteSpace(reasoning))
                    {
                        Add(result, MessagePart.KindReasoning, reasoning);
                    }

                    break;

                case "tool-call" when block["tool"] is JsonObject tool:
                    var summary = DescribeTool(tool);
                    var callId = tool["id"]?.GetValue<string>();

                    // 摘要一律显示；补上 id 是为了让审批卡片能反查这次调用的完整参数。
                    result.Add(new MessagePart(MessagePart.KindTool, summary)
                    {
                        Ref = string.IsNullOrWhiteSpace(callId) ? null : callId
                    });
                    break;
            }
        }

        return result;
    }

    /// <summary>
    /// 从 content 里收集「工具调用 id → 详细请求」。审批卡片用它显示到底要做什么。
    ///
    /// 单独走一遍而不是塞进 <see cref="MessagePart"/>：详情可达上千字符且只在审批时需要，
    /// 挂在每个片段上会让长会话的渲染快照变重。
    /// </summary>
    public static Dictionary<string, string> ExtractToolDetails(JsonNode? content)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);

        if (content is not JsonArray parts) return result;

        foreach (var part in parts)
        {
            if (part is not JsonObject block) continue;
            if (block["type"]?.GetValue<string>() != "tool-call") continue;
            if (block["tool"] is not JsonObject tool) continue;

            var id = Text(tool["id"]);
            if (id.Length == 0) continue;

            result[id] = DescribeToolRequest(tool);
        }

        return result;
    }

    private static void Add(List<MessagePart> target, string kind, string? text)    {
        if (string.IsNullOrWhiteSpace(text)) return;

        var clean = text.Trim();

        // 连续重复的同一行只留一条：「TaskCreate」「深度思考」这类常常连着来好几遍。
        if (target.Count > 0 && target[^1].Kind == kind && target[^1].Text == clean) return;

        target.Add(new MessagePart(kind, clean));
    }

    /// <summary>
    /// 一次工具调用 → 一行摘要。
    ///
    /// 只看 <c>name</c> 不够稳：ACP 的 tool 里 name 可能缺失、可能被包成 <c>mcp__server__tool</c>，
    /// 而 <c>title</c> 往往是 UI 文案（「开始时间：2026/12/06 …」）而不是工具名。
    /// 早期实现拿 title 兜底，结果本该显示「编辑 xxx」的行被换成了那段文案。
    ///
    /// 这里分三层：认识的工具名 → 按参数形状推断 → 清理后的 title / name。
    /// </summary>
    private static string DescribeTool(JsonObject tool)
    {
        var rawName = Text(tool["name"]);
        var title = Text(tool["title"]);
        var args = tool["args"] as JsonObject ?? [];

        var line = ByName(rawName, args) ?? InferFromArgs(args) ?? FallbackText(title, rawName);

        if (string.IsNullOrWhiteSpace(line)) line = "工具调用";

        // 失败的调用要显眼一点，别让人以为成功了。
        var status = tool["status"]?.GetValue<string>() ?? "";
        if (status is "failed" or "error" or "rejected") line += "（失败）";

        // 摘要必须是一行：路径或命令里若带换行，会把整个列表撑乱。
        return OneLine(line);
    }

    /// <summary>
    /// 审批卡片要显示的「到底要做什么」：工具名 + 具体内容（命令 / 网址 / 路径）。
    ///
    /// 与 <see cref="DescribeTool"/> 的区别：那是聊天流里的一行摘要，会截断到 120 字符、只取第一行、
    /// 剥掉编码样板。审批时这些恰恰是**用户要判断的东西**，所以这里保留完整命令与多行。
    ///
    /// 背景：IDE 的 <c>pendingPermissions</c> 只下发 <c>{requestId, title, options}</c>，
    /// 其中 <c>title</c> 就是工具显示名（"PowerShell"），光靠它无法判断该不该放行。
    /// 真正的参数在消息流的 tool-call 里，按 <c>requestId == tool.id</c> 关联。
    /// </summary>
    public static string DescribeToolRequest(JsonObject tool)
    {
        var name = ToolDisplayName(tool);
        var args = tool["args"] as JsonObject ?? [];
        var detail = RequestDetail(args);

        return detail.Length == 0 ? name : $"{name}\n{detail}";
    }

    /// <summary>工具显示名。name 缺失时退到 title，但要避开「开始时间：…」这类 UI 文案。</summary>
    public static string ToolDisplayName(JsonObject tool)
    {
        var raw = Text(tool["name"]);

        if (raw.Length > 0)
        {
            // mcp__server__tool 只留最后一段，前面那堆命名空间对判断没帮助。
            var parts = raw.Split("__", StringSplitOptions.RemoveEmptyEntries);
            return parts.Length > 1 ? parts[^1] : raw;
        }

        var title = Text(tool["title"]);
        return FallbackText(title, "") is { Length: > 0 } fallback ? fallback : "工具调用";
    }

    /// <summary>挑出最值得看的那一个参数，多行保留。</summary>
    private static string RequestDetail(JsonObject args)
    {
        // 命令类：完整保留（含多行），只去掉编码样板前缀。
        var command = Text(args["command"]);

        if (command.Length == 0 && args["commands"] is JsonArray steps && steps.Count > 0)
        {
            command = Text(steps[0]);
        }

        if (command.Length > 0) return Trim(StripEncodingPreamble(command), 2000);

        // 网址类：HTTP 访问确认卡片的关键就是这个地址。
        var url = Text(args["url"]);
        if (url.Length > 0) return Trim(url, 500);

        // 脚本 / 代码类。
        var script = Text(args["script"]);
        if (script.Length > 0) return Trim(script, 2000);

        // 文件类：路径要完整，别压成「开头…文件名」。
        foreach (var key in new[] { "file_path", "path", "filePath", "notebook_path" })
        {
            var path = Text(args[key]);
            if (path.Length > 0) return Trim(path, 500);
        }

        var pattern = Text(args["pattern"]);
        if (pattern.Length > 0)
        {
            var where = Text(args["path"]) is { Length: > 0 } p ? $"  (在 {p})" : "";
            return Trim(pattern + where, 500);
        }

        // 都没命中：把参数原样贴出来（限制长度），总比只显示一个工具名有用。
        return args.Count == 0 ? "" : Trim(args.ToJsonString(), 800);
    }

    /// <summary>去掉 `[Console]::OutputEncoding=…;` 这类编码样板，它们是 Desk 注入的，不是用户要审的命令。</summary>
    private static string StripEncodingPreamble(string command)
    {
        var segments = command.Split(';');

        var kept = segments
            .SkipWhile(segment =>
                segment.Contains("OutputEncoding", StringComparison.OrdinalIgnoreCase)
                || segment.Contains("BD_OUTPUT_ENCODING", StringComparison.OrdinalIgnoreCase)
                || segment.TrimStart().StartsWith("chcp", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        var result = kept.Length > 0 ? string.Join(';', kept) : command;

        return result.Trim();
    }

    /// <summary>按工具名认。名字做归一化，容忍 mcp__ / 驼峰 / 下划线等写法。</summary>
    private static string? ByName(string rawName, JsonObject args)
    {
        // 只留字母并转小写：Read / read_file / mcp__fs__read / PowerShell 都能落到同一串。
        var name = new string(rawName.Where(char.IsLetter).ToArray()).ToLowerInvariant();
        if (name.Length == 0) return null;

        if (name.StartsWith("read", StringComparison.Ordinal)) return ReadLine(args);
        if (name.StartsWith("edit", StringComparison.Ordinal) || name.Contains("patch") || name.Contains("replace"))
            return EditLine(args);
        if (name.StartsWith("write", StringComparison.Ordinal) || name.StartsWith("createfile", StringComparison.Ordinal))
            return WriteLine(args);
        if (name.StartsWith("grep", StringComparison.Ordinal) || name.Contains("search")) return SearchLine("搜索", args);
        if (name.StartsWith("glob", StringComparison.Ordinal) || name.StartsWith("find", StringComparison.Ordinal))
            return SearchLine("查找", args);
        if (name.StartsWith("powershell", StringComparison.Ordinal) || name.StartsWith("bash", StringComparison.Ordinal)
            || name.StartsWith("shell", StringComparison.Ordinal) || name.StartsWith("terminal", StringComparison.Ordinal)
            || name.StartsWith("execute", StringComparison.Ordinal) || name.StartsWith("run", StringComparison.Ordinal))
            return RunLine(args);
        if (name.StartsWith("webfetch", StringComparison.Ordinal) || name.StartsWith("fetch", StringComparison.Ordinal))
            return "抓取 " + Detail(Text(args["url"]));
        if (name.StartsWith("websearch", StringComparison.Ordinal) || name.Contains("searchweb"))
            return "搜索网络 " + Detail(Text(args["query"]));
        if (name.StartsWith("viewimage", StringComparison.Ordinal) || name.Contains("image"))
            return "查看图片 " + Detail(Text(args["image_path"]) is { Length: > 0 } p ? ShortenPath(p) : "");
        if (name.StartsWith("readlints", StringComparison.Ordinal) || name.Contains("lints")) return LintLine(args);
        if (name.StartsWith("skill", StringComparison.Ordinal)) return "技能 " + Detail(Text(args["skill"]));

        if (name.StartsWith("browser", StringComparison.Ordinal)) return BrowserLine(name, args);

        if (name.StartsWith("taskoutput", StringComparison.Ordinal)) return "等待任务 " + Detail(Text(args["task_id"]));
        if (name.StartsWith("taskcreate", StringComparison.Ordinal)) return "新建任务";
        if (name.StartsWith("taskupdate", StringComparison.Ordinal)) return "更新任务";
        if (name.StartsWith("tasklist", StringComparison.Ordinal) || name.StartsWith("taskget", StringComparison.Ordinal)) return "查看任务";

        return null;
    }

    private static string BrowserLine(string name, JsonObject args)
    {
        if (name.Contains("navigate") || name.Contains("open")) return "打开 " + Detail(Text(args["url"]));
        if (name.Contains("snapshot")) return "查看页面";
        if (name.Contains("click") || name.Contains("mouseclick")) return "点击元素";
        if (name.Contains("fill")) return "填写表单";
        if (name.Contains("type") || name.Contains("paste")) return "输入文本";
        if (name.Contains("scroll")) return "滚动页面";
        if (name.Contains("console")) return "读取控制台";
        if (name.Contains("network")) return "查看网络";
        if (name.Contains("screenshot")) return "截图";
        if (name.Contains("presskey") || name.Contains("press")) return "按键";
        if (name.Contains("history")) return "页面前进/后退";
        if (name.Contains("tab")) return "切换标签页";
        if (name.Contains("select")) return "选择选项";
        if (name.Contains("drag")) return "拖拽元素";

        return "浏览器操作";
    }

    /// <summary>
    /// 名字认不出时，靠参数形状判断。文件类工具的参数长得很有辨识度，
    /// 这比依赖 name 靠谱得多，也不会把 UI 文案当成工具名显示出来。
    /// </summary>
    private static string? InferFromArgs(JsonObject args)
    {
        if (args.Count == 0) return null;

        var path = Text(args["file_path"]) is { Length: > 0 } p ? p : Text(args["path"]);

        // 编辑的特征：同时带原文与替换文。
        if (Text(args["old_string"]).Length > 0 || Text(args["new_string"]).Length > 0) return EditLine(args);

        if (path.Length > 0 && Text(args["content"]).Length > 0) return WriteLine(args);
        if (Text(args["pattern"]).Length > 0) return SearchLine("搜索", args);

        if (Text(args["command"]).Length > 0 || args["command"] is JsonArray) return RunLine(args);
        if (Text(args["url"]).Length > 0) return "打开 " + Detail(Text(args["url"]));

        if (path.Length > 0) return ReadLine(args);

        return null;
    }

    /// <summary>
    /// 实在认不出才用 title/名字，而且要先剔掉「开始时间：…」这类纯 UI 文案——
    /// 那正是之前把正常摘要覆盖掉的原因。
    /// </summary>
    private static string FallbackText(string title, string rawName)
    {
        var candidate = OneLine(title);

        if (candidate.Length == 0 || LooksLikeUiText(candidate))
        {
            candidate = OneLine(rawName);
        }

        return candidate.Length == 0 || LooksLikeUiText(candidate) ? "工具调用" : Trim(candidate, 60);
    }

    private static bool LooksLikeUiText(string text) =>
        text.Contains("开始时间", StringComparison.Ordinal)
        || text.Contains("结束时间", StringComparison.Ordinal)
        || text.StartsWith("2026", StringComparison.Ordinal)
        || text.StartsWith("2025", StringComparison.Ordinal)
        || text.Length > 200;

    private static string OneLine(string text) =>
        string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()));

    private static string Trim(string text, int max) => text.Length <= max ? text : text[..max] + "…";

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
