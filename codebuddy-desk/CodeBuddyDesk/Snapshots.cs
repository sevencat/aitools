namespace CodeBuddyDesk;

// 界面只读不可变快照，后台线程只改 DeskModel 的内部状态；两者之间用 Revision 判断是否需要重绘。

public sealed record OptionSnapshot(string Id, string Label, string? Kind);

/// <summary>
/// 一次待处理的审批或确认请求。只有未处理的会留在这里：
/// 处理掉之后就不再保留（历史上允许删除），未处理的绝不删除。
/// </summary>
public sealed record ApprovalSnapshot(string RequestId, string Title, IReadOnlyList<OptionSnapshot> Options);

public sealed record MessageSnapshot(string Id, string Role, string Text, bool Streaming, bool IsTool = false);

public sealed record ConversationSnapshot(
    string Id,
    string Title,
    string Activity,
    bool HasInflight,
    IReadOnlyList<MessageSnapshot> Messages,
    IReadOnlyList<ApprovalSnapshot> Pending)
{
    public bool Waiting => Pending.Count > 0;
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
