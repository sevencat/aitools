using System.Text;

namespace CodeBuddyDesk;

/// <summary>
/// 所有 IDE 实例的聚合状态。后台线程写、界面线程读快照，全部在锁内完成。
/// 每条消息按 id 原地更新（IDE 的助手消息是流式的，同一个 id 会被反复 upsert）。
/// </summary>
public sealed class DeskModel
{
    /// <summary>
    /// 每个对话只保留最近这么多条消息，更早的直接丢弃。
    /// 界面与 Octopus 端都按同一份数据渲染，所以「太长直接删」对两边一致。
    /// </summary>
    public const int MaxMessagesPerConversation = 32;

    private readonly object _gate = new();
    private readonly Dictionary<int, InstanceState> _instances = new();
    private long _revision;

    public string HostStatus { get; private set; } = "未启动";
    public int HostPort { get; private set; }
    public string HostDeviceId { get; private set; } = "";
    public int Clients { get; private set; }

    public long Revision
    {
        get { lock (_gate) return _revision; }
    }

    public void Touch() { lock (_gate) _revision++; }

    public void SetHost(string status, int port, string deviceId)
    {
        lock (_gate)
        {
            HostStatus = status;
            HostPort = port;
            HostDeviceId = deviceId;
            _revision++;
        }
    }

    public void SetClients(int clients)
    {
        lock (_gate)
        {
            if (Clients == clients) return;
            Clients = clients;
            _revision++;
        }
    }

    public InstanceState Instance(IdeInstance instance) => Get(instance);

    public void MarkConnected(IdeInstance instance, bool connected, string? error = null)
    {
        lock (_gate)
        {
            var state = Get(instance);
            if (state.Connected == connected && state.LastError == error) return;
            state.Connected = connected;
            state.LastError = error;
            _revision++;
        }
    }

    /// <summary>
    /// 删掉一个实例（IDE 进程退出时）。不删的话界面会一直留着一个永远「未连接」的空标签，
    /// 因为 <see cref="SyncTabs"/> 只按快照里的 pid 增删。
    /// </summary>
    public void RemoveInstance(int pid)
    {
        lock (_gate)
        {
            if (_instances.Remove(pid)) _revision++;
        }
    }

    /// <summary>
    /// 删掉一个会话（IDE 里被关闭了）。不删的话界面上会一直留着一个点不开的空会话页。
    /// </summary>
    public void RemoveConversation(IdeInstance instance, string conversationId)
    {
        lock (_gate)
        {
            if (!_instances.TryGetValue(instance.Pid, out var state)) return;

            if (state.Conversations.Remove(conversationId)) _revision++;
        }
    }

    public void SetConversations(IdeInstance instance, IEnumerable<(string Id, string Title)> conversations)
    {
        lock (_gate)
        {
            var state = Get(instance);
            var changed = false;

            foreach (var (id, title) in conversations)
            {
                if (!state.Conversations.TryGetValue(id, out var conversation))
                {
                    conversation = new ConversationState(id);
                    state.Conversations[id] = conversation;
                    changed = true;
                }

                if (conversation.Title != title)
                {
                    conversation.Title = title;
                    changed = true;
                }
            }

            if (changed) _revision++;
        }
    }

    public void UpsertMessage(IdeInstance instance, string conversationId, string messageId, string role, string text, bool streaming, IReadOnlyList<MessagePart>? parts = null, IReadOnlyDictionary<string, string>? toolDetails = null)
    {
        var now = DateTimeOffset.Now;

        lock (_gate)
        {
            var conversation = GetConversation(instance, conversationId);

            // 工具调用的详细请求按 id 存起来，审批卡片要用来显示「到底要做什么」。
            if (toolDetails is { Count: > 0 })
            {
                foreach (var (id, detail) in toolDetails) conversation.ToolDetails[id] = detail;
            }

            // 没有分片时（自检灌入的纯文本）当成单个正文片段。
            parts ??= string.IsNullOrWhiteSpace(text) ? [] : [new MessagePart(MessagePart.KindText, text)];

            if (conversation.Messages.TryGetValue(messageId, out var existing))
            {
                if (existing.Text == text && existing.Streaming == streaming && PartsEqual(existing.Parts, parts)) return;
                existing.Text = text;
                existing.Streaming = streaming;
                existing.IsTool = role == "tool";
                existing.UpdatedAt = now;
                existing.Parts.Clear();
                existing.Parts.AddRange(parts);
            }
            else
            {
                var state = new MessageState(messageId)
                {
                    Role = role,
                    Text = text,
                    Streaming = streaming,
                    IsTool = role == "tool",

                    // 时间记首次出现：之后同一条消息的流式更新不再刷新它，
                    // 否则「输出中」的助手消息会一直显示成当前时间。
                    At = now,
                    UpdatedAt = now
                };

                state.Parts.AddRange(parts);
                conversation.Messages[messageId] = state;
                conversation.Order.Add(messageId);
            }

            Trim(conversation);
            _revision++;
        }
    }

    private static bool PartsEqual(List<MessagePart> left, IReadOnlyList<MessagePart> right)
    {
        if (left.Count != right.Count) return false;

        for (var i = 0; i < left.Count; i++)
        {
            if (left[i] != right[i]) return false;
        }

        return true;
    }

    /// <summary>
    /// 只裁消息，不碰 <see cref="ConversationState.Pending"/>：
    /// 未处理的审批不在这个列表里，因此不会被 32 条上限挤掉。
    /// </summary>
    private static void Trim(ConversationState conversation)
    {
        var excess = conversation.Order.Count - MaxMessagesPerConversation;

        if (excess <= 0) return;

        for (var i = 0; i < excess; i++)
        {
            conversation.Messages.Remove(conversation.Order[i]);
        }

        conversation.Order.RemoveRange(0, excess);
    }

    public void RemoveMessage(IdeInstance instance, string conversationId, string messageId)
    {
        lock (_gate)
        {
            var conversation = GetConversation(instance, conversationId);
            if (!conversation.Messages.Remove(messageId)) return;
            conversation.Order.Remove(messageId);
            _revision++;
        }
    }

    public void ClearMessages(IdeInstance instance, string conversationId)
    {
        lock (_gate)
        {
            var conversation = GetConversation(instance, conversationId);
            conversation.Messages.Clear();
            conversation.Order.Clear();
            _revision++;
        }
    }

    /// <summary>
    /// 更新等待中的审批。未处理的请求永久保留，处理掉的就直接消失——
    /// 它们不参与 <see cref="MaxMessagesPerConversation"/> 的裁剪，永远不会被消息挤掉。
    /// </summary>
    public void ApplyState(
        IdeInstance instance,
        string conversationId,
        string activity,
        bool hasInflight,
        IReadOnlyList<ApprovalSnapshot> pending,
        IReadOnlyList<QuestionSnapshot>? questions = null,
        string? error = null)
    {
        lock (_gate)
        {
            var conversation = GetConversation(instance, conversationId);

            pending ??= [];
            questions ??= [];

            var samePending = conversation.Pending.Count == pending.Count
                && conversation.Pending.Zip(pending).All(p => p.First.RequestId == p.Second.RequestId);

            // 问题只要 requestId 相同就算没变：答案内容变了不必重绘（用户正在输入）。
            var sameQuestions = conversation.Questions.Count == questions.Count
                && conversation.Questions.Zip(questions).All(q => q.First.RequestId == q.Second.RequestId);

            var normalized = string.IsNullOrWhiteSpace(error) ? null : error.Trim();

            if (conversation.Activity == activity && conversation.HasInflight == hasInflight
                && samePending && sameQuestions && conversation.Error == normalized) return;

            conversation.Activity = activity;
            conversation.HasInflight = hasInflight;
            conversation.Error = normalized;
            conversation.StateUpdatedAt = DateTimeOffset.Now;

            if (!samePending)
            {
                conversation.Pending.Clear();
                conversation.Pending.AddRange(pending);
            }

            if (!sameQuestions)
            {
                conversation.Questions.Clear();
                conversation.Questions.AddRange(questions);
            }

            var state = Get(instance);
            state.Activity = activity;
            _revision++;
        }
    }

    /// <summary>界面一次拿到的完整只读视图。</summary>
    public DeskSnapshot Snapshot()
    {
        lock (_gate)
        {
            var instances = new List<InstanceSnapshot>(_instances.Count);

            foreach (var state in _instances.Values.OrderBy(s => s.Instance.Label, StringComparer.OrdinalIgnoreCase))
            {
                var conversations = new List<ConversationSnapshot>(state.Conversations.Count);

                foreach (var conversation in state.Conversations.Values)
                {
                    var messages = new List<MessageSnapshot>(conversation.Order.Count);

                    foreach (var id in conversation.Order)
                    {
                        if (!conversation.Messages.TryGetValue(id, out var message)) continue;
                        messages.Add(new MessageSnapshot(
                            message.Id, message.Role, message.Text, message.Streaming, message.IsTool,
                            [.. message.Parts], message.At, message.UpdatedAt));
                    }

                    // 审批项补上「到底要做什么」：按 requestId 反查工具调用的完整参数。
                    var pending = conversation.Pending
                        .Select(a => a.Detail is not null
                            ? a
                            : a with { Detail = conversation.ToolDetails.GetValueOrDefault(a.RequestId) })
                        .ToList();

                    conversations.Add(new ConversationSnapshot(
                        conversation.Id,
                        string.IsNullOrWhiteSpace(conversation.Title) ? "(未命名对话)" : conversation.Title,
                        conversation.Activity,
                        conversation.HasInflight,
                        messages,
                        pending,
                        [.. conversation.Questions],
                        conversation.Error,
                        conversation.StateUpdatedAt));
                }

                instances.Add(new InstanceSnapshot(
                    state.Instance.Pid,
                    state.Instance.Socket,
                    state.Instance.Label,
                    state.Instance.Cwd ?? "",
                    state.Connected,
                    state.Activity,
                    state.LastError,
                    conversations));
            }

            return new DeskSnapshot(_revision, instances, HostStatus, HostPort, HostDeviceId, Clients);
        }
    }

    private InstanceState Get(IdeInstance instance)
    {
        if (!_instances.TryGetValue(instance.Pid, out var state))
        {
            state = new InstanceState(instance);
            _instances[instance.Pid] = state;
            _revision++;
        }

        // pid 相同但令牌换了（IDE 重启后 pid 复用），用最新令牌覆盖。
        state.Instance = instance;
        return state;
    }

    private ConversationState GetConversation(IdeInstance instance, string conversationId)
    {
        var state = Get(instance);

        if (!state.Conversations.TryGetValue(conversationId, out var conversation))
        {
            conversation = new ConversationState(conversationId);
            state.Conversations[conversationId] = conversation;
            _revision++;
        }

        return conversation;
    }

    public sealed class InstanceState
    {
        public InstanceState(IdeInstance instance) => Instance = instance;

        public IdeInstance Instance { get; set; }
        public bool Connected { get; set; }
        public string Activity { get; set; } = "unknown";
        public string? LastError { get; set; }
        public Dictionary<string, ConversationState> Conversations { get; } = new(StringComparer.Ordinal);
    }

    public sealed class ConversationState
    {
        public ConversationState(string id) => Id = id;

        public string Id { get; }
        public string Title { get; set; } = "";
        public string Activity { get; set; } = "unknown";
        public bool HasInflight { get; set; }

        /// <summary>状态最后一次真正变化的时间；自动继续以它为准，而不是看最后一条消息。</summary>
        public DateTimeOffset StateUpdatedAt { get; set; } = DateTimeOffset.Now;

        /// <summary>
        /// 工具调用 id → 「工具名 + 完整参数」。审批卡片的 <c>requestId</c> 就是这个 id，
        /// 用它反查才能在界面上显示「PowerShell 要跑什么命令」。
        /// </summary>
        public Dictionary<string, string> ToolDetails { get; } = new(StringComparer.Ordinal);

        /// <summary>这一轮的异常说明；null 表示没有错误。</summary>
        public string? Error { get; set; }
        public List<ApprovalSnapshot> Pending { get; } = [];

        /// <summary>待回答的提问（A/B/C 这类选择）。与 Pending 一样不参与消息裁剪。</summary>
        public List<QuestionSnapshot> Questions { get; } = [];

        public Dictionary<string, MessageState> Messages { get; } = new(StringComparer.Ordinal);
        public List<string> Order { get; } = [];
    }

    public sealed class MessageState
    {
        public MessageState(string id) => Id = id;

        public string Id { get; }
        public string Role { get; set; } = "assistant";
        public string Text { get; set; } = "";
        public bool Streaming { get; set; }
        public bool IsTool { get; set; }

        /// <summary>这条消息第一次出现的时间（本地时区），界面标题行右侧用它显示时刻。</summary>
        public DateTimeOffset At { get; set; }

        /// <summary>这条消息最后一次变化的时间，自动继续用它判断是否刚发生过消息活动。</summary>
        public DateTimeOffset UpdatedAt { get; set; }

        public List<MessagePart> Parts { get; } = [];
    }
}
