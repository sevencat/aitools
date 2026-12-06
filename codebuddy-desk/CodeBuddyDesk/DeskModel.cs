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

    public void UpsertMessage(IdeInstance instance, string conversationId, string messageId, string role, string text, bool streaming)
    {
        lock (_gate)
        {
            var conversation = GetConversation(instance, conversationId);
            if (conversation.Messages.TryGetValue(messageId, out var existing))
            {
                if (existing.Text == text && existing.Streaming == streaming) return;
                existing.Text = text;
                existing.Streaming = streaming;
                existing.IsTool = role == "tool";
            }
            else
            {
                conversation.Messages[messageId] = new MessageState(messageId)
                {
                    Role = role,
                    Text = text,
                    Streaming = streaming,
                    IsTool = role == "tool"
                };
                conversation.Order.Add(messageId);
            }

            Trim(conversation);
            _revision++;
        }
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
    public void ApplyState(IdeInstance instance, string conversationId, string activity, bool hasInflight, IReadOnlyList<ApprovalSnapshot> pending)
    {
        lock (_gate)
        {
            var conversation = GetConversation(instance, conversationId);

            var samePending = conversation.Pending.Count == pending.Count
                && conversation.Pending.Zip(pending).All(p => p.First.RequestId == p.Second.RequestId);

            if (conversation.Activity == activity && conversation.HasInflight == hasInflight && samePending) return;

            conversation.Activity = activity;
            conversation.HasInflight = hasInflight;

            if (!samePending)
            {
                conversation.Pending.Clear();
                conversation.Pending.AddRange(pending);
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
                        messages.Add(new MessageSnapshot(message.Id, message.Role, message.Text, message.Streaming, message.IsTool));
                    }

                    conversations.Add(new ConversationSnapshot(
                        conversation.Id,
                        string.IsNullOrWhiteSpace(conversation.Title) ? "(未命名对话)" : conversation.Title,
                        conversation.Activity,
                        conversation.HasInflight,
                        messages,
                        [.. conversation.Pending]));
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
        public List<ApprovalSnapshot> Pending { get; } = [];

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
    }
}
