using System.Linq;

namespace CodeBuddyDesk;

/// <summary>一次「要不要催 agent 继续」的判断结果。</summary>
public sealed record AutoContinueDecision(bool ShouldPrompt, string Reason, string Prompt = "")
{
    public static AutoContinueDecision Skip(string reason) => new(false, reason);
}

/// <summary>
/// 「空闲了就让它继续干活」的决策器。只管**判断**，不碰界面也不发消息，方便单独验证。
///
/// 自动给编码 agent 发指令是有风险的（烧 token、改错文件、无限循环），所以下面每一条都是必须的：
///   <list type="bullet">
///     <item><b>空闲判定</b>：没有 inflight、没有待审批、最后一条不是用户消息（否则 agent 还没开始）；</item>
///     <item><b>空闲时长</b>：连续空闲够 <see cref="IdleBefore"/> 才动，避免两次回复之间的间隙被误判；</item>
///     <item><b>冷却</b>：两次催促之间至少隔 <see cref="MinGap"/>；</item>
///     <item><b>每小时上限</b>：到 <see cref="MaxPerHour"/> 就停，防止无人看管时跑一整夜；</item>
///     <item><b>同任务重复保护</b>：同一批 ready 任务催了 <see cref="MaxRepeatsSameSignature"/> 次、
///           agent 还是回到空闲且任务没变，说明它做不动（或卡住了），不再重复催。</item>
///   </list>
/// </summary>
public sealed class AutoContinueEngine
{
    /// <summary>自动继续时发送固定文案，不附带任务数量、ID 或标题。</summary>
    public const string ContinuationPrompt =
        "继续，按项目规则挑最高优先级的认领并推进；完成后用 bds close 关掉。";

    public TimeSpan IdleBefore { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>即便已经空闲，也要离最后一次真实状态变化至少这么久才催。</summary>
    public TimeSpan MinSilenceAfterState { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan MinGap { get; init; } = TimeSpan.FromSeconds(45);
    public int MaxPerHour { get; init; } = 10;
    public int MaxRepeatsSameSignature { get; init; } = 3;

    private sealed class ConversationState
    {
        public DateTimeOffset? IdleSince;
        public string LastSignature = "";
        public int Repeats;
    }

    private readonly object _gate = new();
    private readonly Dictionary<(int Pid, string ConversationId), ConversationState> _states = [];

    private DateTimeOffset _hourStart;
    private int _hourCount;
    private DateTimeOffset _lastDispatchAt = DateTimeOffset.MinValue;

    /// <summary>上次没催的原因，界面与日志用。</summary>
    public string LastReason { get; private set; } = "";

    /// <summary>本小时已经催了几次。</summary>
    public int DispatchedThisHour { get { lock (_gate) return _hourCount; } }

    /// <summary>IDE 的这些活动状态都算「还在忙」，哪怕 hasInflight 暂时是 false。</summary>
    public static bool IsBusyActivity(string? activity) =>
        activity is not null &&
        (activity.Equals("running", StringComparison.OrdinalIgnoreCase) ||
         activity.Equals("preparing", StringComparison.OrdinalIgnoreCase) ||
         activity.Equals("working", StringComparison.OrdinalIgnoreCase) ||
         activity.Equals("thinking", StringComparison.OrdinalIgnoreCase) ||
         activity.Equals("cancelling", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 检测「请求已经发出去，但状态又回到空闲，始终没收到回复」。
    /// 这类情况通常就是模型侧报了 MAX_TOKENS 之类的错，只是 IDE 没把错误写进 ACP。
    /// </summary>
    public static bool IsUnansweredRequest(
        ConversationSnapshot conversation,
        DateTimeOffset now,
        TimeSpan? grace = null)
    {
        if (conversation.Failed || conversation.HasInflight || conversation.Waiting) return false;
        if (IsBusyActivity(conversation.Activity)) return false;

        var last = conversation.Messages.LastOrDefault();
        if (last?.Role != "user") return false;

        var lastActivity = last.UpdatedAt != default ? last.UpdatedAt : last.At;
        var stateAt = conversation.StateUpdatedAt != default ? conversation.StateUpdatedAt : lastActivity;
        var quietSince = stateAt > lastActivity ? stateAt : lastActivity;

        return now - quietSince >= (grace ?? TimeSpan.FromSeconds(10));
    }

    public AutoContinueDecision Evaluate(
        int pid,
        string conversationId,
        bool idle,
        string? lastMessageRole,
        IReadOnlyList<BeadsIssue> ready,
        DateTimeOffset now,
        DateTimeOffset? lastStateAt = null)
    {
        lock (_gate)
        {
            if (!_states.TryGetValue((pid, conversationId), out var state))
            {
                state = new ConversationState();
                _states[(pid, conversationId)] = state;
            }

            // 只在「真的在干活」时清掉空闲起点，其余情况都累计空闲时长。
            if (!idle)
            {
                state.IdleSince = null;

                // 注意：这里**不能**把 Repeats 清零。否则「催一次 → agent 干一下 → 又空闲 → 再催」
                // 会永远持续下去，同批任务的重复保护形同不存在。只有 bds ready 变了才应该重置计数。
                return Remember(AutoContinueDecision.Skip("agent 正在工作"));
            }

            state.IdleSince ??= now;

            if (now - state.IdleSince < IdleBefore)
            {
                return Remember(AutoContinueDecision.Skip($"空闲 {Seconds(now - state.IdleSince!.Value)}s，未到 {Seconds(IdleBefore)}s"));
            }

            if (lastStateAt is { } stateAt && stateAt != default &&
                now - stateAt < MinSilenceAfterState)
            {
                return Remember(AutoContinueDecision.Skip(
                    $"距状态变化 {Seconds(now - stateAt)}s，未到 {Seconds(MinSilenceAfterState)}s"));
            }

            // 最后一条是用户消息 = 上一句还没被回答，这时再发只会排队堆积。
            if (string.Equals(lastMessageRole, "user", StringComparison.Ordinal))
            {
                return Remember(AutoContinueDecision.Skip("上一条用户消息还没有答复"));
            }

            if (ready.Count == 0)
            {
                return Remember(AutoContinueDecision.Skip("bds ready 里没有可做的任务"));
            }

            if (now - _lastDispatchAt < MinGap)
            {
                return Remember(AutoContinueDecision.Skip($"冷却中（{Seconds(MinGap - (now - _lastDispatchAt))}s）"));
            }

            if (now - _hourStart > TimeSpan.FromHours(1))
            {
                _hourStart = now;
                _hourCount = 0;
            }

            if (_hourCount >= MaxPerHour)
            {
                return Remember(AutoContinueDecision.Skip($"本小时已达上限 {MaxPerHour} 次"));
            }

            var signature = Signature(ready);

            if (signature == state.LastSignature && state.Repeats >= MaxRepeatsSameSignature)
            {
                return Remember(AutoContinueDecision.Skip(
                    $"同一批任务已催 {state.Repeats} 次仍无进展，暂停（等 bds ready 变化）"));
            }

            return Remember(new AutoContinueDecision(true, $"bds ready 有 {ready.Count} 个任务", ContinuationPrompt));
        }
    }

    /// <summary>真发出去之后调用，记账。</summary>
    public void MarkDispatched(int pid, string conversationId, IReadOnlyList<BeadsIssue> ready, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (!_states.TryGetValue((pid, conversationId), out var state))
            {
                state = new ConversationState();
                _states[(pid, conversationId)] = state;
            }

            var signature = Signature(ready);

            state.Repeats = signature == state.LastSignature ? state.Repeats + 1 : 1;
            state.LastSignature = signature;
            state.IdleSince = null;

            _lastDispatchAt = now;

            if (now - _hourStart > TimeSpan.FromHours(1))
            {
                _hourStart = now;
                _hourCount = 0;
            }

            _hourCount++;
        }
    }

    /// <summary>新的一批任务出现了（bds ready 变了），清掉重复计数，允许再催。</summary>
    public void Forget(int pid, string conversationId)
    {
        lock (_gate)
        {
            if (_states.TryGetValue((pid, conversationId), out var state))
            {
                state.LastSignature = "";
                state.Repeats = 0;
            }
        }
    }

    public string Describe(int pid, string conversationId)
    {
        lock (_gate)
        {
            if (!_states.TryGetValue((pid, conversationId), out var state)) return "自动继续：等待空闲";

            var repeats = state.LastSignature.Length == 0 ? "" : $" · 同批已催 {state.Repeats} 次";
            return $"自动继续：{LastReason}{repeats}";
        }
    }

    private AutoContinueDecision Remember(AutoContinueDecision decision)
    {
        LastReason = decision.Reason;
        return decision;
    }

    private static string Signature(IReadOnlyList<BeadsIssue> ready) =>
        string.Join(",", ready.Select(i => i.Id).OrderBy(id => id, StringComparer.Ordinal));

    private static int Seconds(TimeSpan span) => (int)Math.Round(span.TotalSeconds);
}
