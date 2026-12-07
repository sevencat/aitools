namespace CodeBuddyDesk;

/// <summary>
/// 一轮实例同步要做的事。纯数据，不碰管道也不碰界面，方便单独验证。
/// </summary>
public sealed record InstanceSyncPlan(
    IReadOnlyList<IdeInstance> Connect,
    IReadOnlyList<IdeInstance> Reconnect,
    IReadOnlyList<int> Remove)
{
    public bool IsEmpty => Connect.Count == 0 && Reconnect.Count == 0 && Remove.Count == 0;
}

/// <summary>
/// 把「目录里有哪些实例」与「当前已连接哪些」对齐。
///
/// 定期扫描最难的不是发现新增，而是<b>别把好连接误杀</b>。IDE 会时不时重写
/// <c>&lt;pid&gt;.json</c>（令牌刷新），扫描时正好读到半个文件就会解析失败——
/// 如果把这当成「实例消失」，一条正常连接会被反复断掉重连。所以这里分三种情况：
///
/// <list type="bullet">
///   <item>进程已退出 → 移除（连标签一起清掉，否则留个永远「未连接」的空页）；</item>
///   <item>进程还活着、但这次没扫到 → <b>保持不动</b>（多半是文件正在被重写）；</item>
///   <item>进程还活着、端点（管道名或令牌）变了 → 重连（旧令牌已经失效，不换会一直连不上）。</item>
/// </list>
/// </summary>
public static class InstanceSync
{
    public static InstanceSyncPlan Plan(
        IReadOnlyList<IdeInstance> existing,
        IReadOnlyList<IdeInstance> scanned,
        Func<int, bool> isAlive,
        bool forceReconnect = false)
    {
        var wanted = new Dictionary<int, IdeInstance>();

        foreach (var instance in scanned) wanted[instance.Pid] = instance;

        var connect = new List<IdeInstance>();
        var reconnect = new List<IdeInstance>();
        var remove = new List<int>();

        var existingPids = new HashSet<int>();

        foreach (var instance in existing)
        {
            existingPids.Add(instance.Pid);

            if (forceReconnect)
            {
                // 手动「刷新」= 全部重来一遍。
                reconnect.Add(wanted.TryGetValue(instance.Pid, out var fresh) ? fresh : instance);
                continue;
            }

            if (!isAlive(instance.Pid))
            {
                remove.Add(instance.Pid);
                continue;
            }

            if (!wanted.TryGetValue(instance.Pid, out var current))
            {
                // 活着但没扫到：文件正在被重写，保持现有连接。
                continue;
            }

            if (!SameEndpoint(instance, current)) reconnect.Add(current);
        }

        foreach (var instance in scanned)
        {
            if (existingPids.Contains(instance.Pid)) continue;

            connect.Add(instance);
        }

        // 重连也是「用新端点建连接」，和新增合并执行，但分开统计便于日志区分。
        return new InstanceSyncPlan(connect, reconnect, remove);
    }

    /// <summary>管道名与令牌都一致才算同一个端点；updatedAt 每次都变，不参与比较。</summary>
    public static bool SameEndpoint(IdeInstance left, IdeInstance right) =>
        string.Equals(left.Socket, right.Socket, StringComparison.Ordinal)
        && string.Equals(left.Token, right.Token, StringComparison.Ordinal);
}
