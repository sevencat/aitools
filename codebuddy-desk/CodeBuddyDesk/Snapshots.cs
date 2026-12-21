namespace CodeBuddyDesk;

// 界面只读不可变快照，后台线程只改 DeskModel 的内部状态；两者之间用 Revision 判断是否需要重绘。

public sealed record OptionSnapshot(string Id, string Label, string? Kind);

/// <summary>
/// 一次待处理的审批或确认请求。只有未处理的会留在这里：
/// 处理掉之后就不再保留（历史上允许删除），未处理的绝不删除。
/// </summary>
/// <param name="Detail">
/// 到底要做什么：工具名 + 完整参数（命令 / 网址 / 路径）。
/// IDE 下发的 <see cref="Title"/> 只是工具显示名（"PowerShell"），
/// 光看它无法判断该不该放行；这里是按 <c>requestId == tool.id</c> 从消息流里反查出来的。
/// 查不到时为 null，界面退回只显示标题。
/// </param>
public sealed record ApprovalSnapshot(
    string RequestId,
    string Title,
    IReadOnlyList<OptionSnapshot> Options,
    string? Detail = null);

public sealed record MessageSnapshot(
    string Id,
    string Role,
    string Text,
    bool Streaming,
    bool IsTool = false,
    IReadOnlyList<MessagePart>? Parts = null,
    DateTimeOffset At = default,
    DateTimeOffset UpdatedAt = default)
{
    /// <summary>界面按片段渲染；没有分片（或旧数据）时退回整段文本。</summary>
    public IReadOnlyList<MessagePart> Segments => Parts is { Count: > 0 } parts
        ? parts
        : string.IsNullOrWhiteSpace(Text) ? [] : [new MessagePart(MessagePart.KindText, Text)];
}

/// <summary>
/// 一个问题里的单个选项。IDE 侧的 options 是**纯字符串数组**（`options.filter(a =&gt; typeof a == "string")`），
/// 所以这里就用字符串本身当值，回给服务端时也原样回这个字符串。
/// </summary>
public sealed record QuestionOptionSnapshot(string Label)
{
    /// <summary>界面上的 A/B/C 记号。</summary>
    public static string LetterFor(int index) => index < 26 ? ((char)('A' + index)).ToString() : (index + 1).ToString();
}

/// <summary>
/// 一个待回答的问题（IDE 的提问卡片）。
/// 协议形状：<c>{ id, question, options: string[], multiSelect? }</c>。
/// <c>options</c> 为空表示要用户自己输入文字。
/// </summary>
public sealed record QuestionItemSnapshot(
    string Id,
    string Question,
    IReadOnlyList<QuestionOptionSnapshot> Options,
    bool MultiSelect)
{
    public bool IsFreeText => Options.Count == 0;
}

/// <summary>
/// 一次「让用户选 A/B/C」的提问。与审批（<see cref="ApprovalSnapshot"/>）是两套机制：
/// 审批回 <c>optionId</c>，提问回 <c>answers</c>。
/// </summary>
public sealed record QuestionSnapshot(
    string RequestId,
    string Title,
    IReadOnlyList<QuestionItemSnapshot> Questions);

public sealed record ConversationSnapshot(
    string Id,
    string Title,
    string Activity,
    bool HasInflight,
    IReadOnlyList<MessageSnapshot> Messages,
    IReadOnlyList<ApprovalSnapshot> Pending,
    IReadOnlyList<QuestionSnapshot>? Questions = null,
    string? Error = null,
    DateTimeOffset StateUpdatedAt = default)
{
    /// <summary>有任一项在等人：审批或提问。用于 tab 提醒、手机端状态与自动继续的拦截。</summary>
    public bool Waiting => Pending.Count > 0 || OpenQuestions.Count > 0;

    /// <summary>还没拿到标题的会话：界面不显示，也不推送到中转。</summary>
    public bool IsUnnamed => string.IsNullOrWhiteSpace(Title) || Title == "(未命名对话)";

    /// <summary>待回答的提问（A/B/C 选择、自由输入）。</summary>
    public IReadOnlyList<QuestionSnapshot> OpenQuestions => Questions ?? [];

    /// <summary>同上，名字更直白，供界面判断用。</summary>
    public bool NeedsInput => Waiting;

    /// <summary>
    /// 这一轮以异常收尾（上下文超限、请求失败、被中断等）。
    /// IDE 会停在「重试」上等用户点，而在 Desk 这边以前完全看不到 ——
    /// <c>state.error</c> 没解析，报错消息又是空正文被当空消息跳过了。
    /// </summary>
    public bool Failed => !string.IsNullOrWhiteSpace(Error)
        || string.Equals(Activity, "error", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Activity, "interrupted", StringComparison.OrdinalIgnoreCase);
}

public sealed record InstanceSnapshot(
    int Pid,
    string Socket,
    string Label,
    string Cwd,
    bool Connected,
    string Activity,
    string? LastError,
    IReadOnlyList<ConversationSnapshot> Conversations);

public sealed record DeskSnapshot(
    long Revision,
    IReadOnlyList<InstanceSnapshot> Instances,
    string HostStatus,
    int HostPort,
    string HostDeviceId,
    int Clients)
{
    public static readonly DeskSnapshot Empty = new(0, [], "未启动", 0, "", 0);
}
