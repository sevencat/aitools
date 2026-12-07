namespace CodeBuddyDesk;

/// <summary>
/// 一次会话列表刷新的同步计划。
/// <paramref name="Truncated"/> 为 true 表示有新会话因订阅上限被放弃。
/// </summary>
public sealed record ConversationAttachPlan(
    IReadOnlyList<(string Id, string Title)> Attach,
    IReadOnlyList<string> Remove,
    bool Truncated)
{
    public bool IsEmpty => Attach.Count == 0 && Remove.Count == 0;
}

/// <summary>
/// 「哪些会话要新订阅、哪些已经关闭」的判定。
///
/// 抽成纯函数是为了能单独验证：真正的 <c>conversation/attach</c> 要走 IDE 管道，
/// 自检里没法凭空造一个会话出来。
/// </summary>
public static class ConversationSync
{
    /// <summary>
    /// <paramref name="subscribed"/> 是已订阅的会话 id，<paramref name="listed"/> 是刚拉到的列表
    /// （保持服务端顺序，最新的在前），<paramref name="limit"/> 是本次请求的 limit。
    ///
    /// <b>删除判据</b>：只有「这次返回的数量小于 limit」才敢认为列表是完整的，
    /// 这时不在返回里的已订阅会话就是被 IDE 关掉了。
    /// 数量正好等于 limit 说明可能被截断（会话多于 limit 个），此时一律不删 ——
    /// 否则会把界面上还看得见的旧会话误删。
    /// </summary>
    public static ConversationAttachPlan Plan(
        IReadOnlySet<string> subscribed,
        IReadOnlyList<(string Id, string Title)> listed,
        int maxSubscriptions,
        int limit)
    {
        var attach = new List<(string Id, string Title)>();
        var room = maxSubscriptions - subscribed.Count;
        var truncated = false;

        foreach (var (id, title) in listed)
        {
            if (subscribed.Contains(id)) continue;

            // 已经在结果里的不重复加（服务端偶发重复项）。
            if (attach.Any(a => a.Id == id)) continue;

            if (room <= 0)
            {
                truncated = true;
                continue;
            }

            attach.Add((id, title));
            room--;
        }

        // 列表可能被截断时不判断删除。
        var remove = new List<string>();

        if (listed.Count < limit)
        {
            var present = new HashSet<string>(listed.Select(item => item.Id), StringComparer.Ordinal);

            foreach (var id in subscribed)
            {
                if (!present.Contains(id)) remove.Add(id);
            }
        }

        return new ConversationAttachPlan(attach, remove, truncated);
    }
}
