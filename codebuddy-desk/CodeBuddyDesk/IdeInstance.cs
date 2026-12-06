namespace CodeBuddyDesk;

/// <summary>
/// 一个 CodeBuddy IDE 实例的本地 bridge 描述，来自 ~/.codebuddy/ide-acp/&lt;pid&gt;.json。
/// 令牌每次 IDE 启动都会变，所以只在连接时读，不缓存到别处。
/// </summary>
public sealed record IdeInstance(
    int Pid,
    string Socket,
    string Token,
    string? Cwd,
    DateTimeOffset UpdatedAt,
    bool Alive)
{
    /// <summary>界面和日志里用的短标识：pid + 工作区目录名。</summary>
    public string Label => Cwd is { Length: > 0 } cwd
        ? $"{Path.GetFileName(cwd.TrimEnd('\\', '/'))} ({Pid})"
        : $"pid {Pid}";
}
