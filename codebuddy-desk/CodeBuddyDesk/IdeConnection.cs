using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeBuddyDesk;

/// <summary>
/// 一条到某个 CodeBuddy IDE 实例的连接（命名管道上的换行分隔 JSON-RPC 2.0）。
///
/// 协议来自 IDE 的 TerminalBridgeServer：
///   bridge/initialize → conversation/list → conversation/attach（一条连接最多 8 个会话）
///   ← conversation/messages / conversation/state
///   → prompt/submit、prompt/cancel、permission/respond、question/respond
///
/// 一个实例一条连接，因此多开多个 IDE 窗口就是多个 IdeConnection。
/// </summary>
public sealed class IdeConnection : IAsyncDisposable
{
    private const string PipePrefix = @"\\.\pipe\";
    private const int ProtocolVersion = 1;
    private const int MaxSubscriptions = 8;

    private readonly IdeInstance _instance;
    private readonly DeskModel _model;
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<long, TaskCompletionSource<JsonNode?>> _pending = new();
    private readonly HashSet<string> _subscribed = new(StringComparer.Ordinal);

    private NamedPipeClientStream? _pipe;
    private StreamWriter? _writer;
    private long _nextId;
    private Task? _loop;

    public IdeConnection(IdeInstance instance, DeskModel model)
    {
        _instance = instance;
        _model = model;
    }

    public IdeInstance Instance => _instance;

    public bool IsConnected { get; private set; }

    public void Start() => _loop ??= Task.Run(() => RunAsync(_stop.Token));

    // ------------------------------------------------------------------ 生命周期

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await ConnectAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 我们自己要停了。
                return;
            }
            catch (Exception error)
            {
                // 连接超时也会抛 OperationCanceledException，必须能和上面区分开，否则永远不重试。
                IsConnected = false;
                _model.MarkConnected(_instance, false, error.Message);

                // 断线是常态（IDE 关了、重启了），记 info 级别即可；但要有痕迹，否则排查时一片空白。
                AppLog.Error($"ide-connect[{_instance.Pid}]", error, $"cwd={_instance.Cwd}");
            }
            finally
            {
                ClosePipe();
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task ConnectAsync(CancellationToken cancellationToken)
    {
        var name = _instance.Socket.StartsWith(PipePrefix, StringComparison.Ordinal)
            ? _instance.Socket[PipePrefix.Length..]
            : _instance.Socket;

        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);

        using (var connectLimit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            connectLimit.CancelAfter(TimeSpan.FromSeconds(5));
            await pipe.ConnectAsync(connectLimit.Token).ConfigureAwait(false);
        }

        _pipe = pipe;
        _writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };

        // 读循环必须先跑起来：后面的 initialize 要等它的回包，没人读的话永远等不到。
        using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 8192, leaveOpen: true);
        var readLoop = Task.Run(() => ReadLoopAsync(reader, cancellationToken), cancellationToken);

        var init = await RequestAsync("bridge/initialize", new JsonObject
        {
            ["token"] = _instance.Token,
            ["protocolVersion"] = ProtocolVersion,
            ["client"] = new JsonObject
            {
                ["name"] = "CodeBuddyDesk",
                ["version"] = "1.0",
                ["kind"] = "standalone"
            }
        }, TimeSpan.FromSeconds(8), cancellationToken).ConfigureAwait(false);

        if (init is null || init["protocolVersion"] is null)
        {
            throw new InvalidOperationException("bridge/initialize 没有得到答复");
        }

        IsConnected = true;
        _model.MarkConnected(_instance, true);

        // 先拿会话列表，再把每一个都订阅上（IDE 一条连接最多 8 个）。
        var list = await RequestAsync("conversation/list", new JsonObject { ["limit"] = 20 }, TimeSpan.FromSeconds(8), cancellationToken)
            .ConfigureAwait(false);

        var conversations = new List<(string Id, string Title)>();

        if (list?["conversations"] is JsonArray items)
        {
            foreach (var item in items)
            {
                if (item?["conversationId"] is not JsonValue value || !value.TryGetValue<string>(out var id)) continue;
                if (string.IsNullOrEmpty(id)) continue;
                var title = item["title"] is JsonValue titleValue && titleValue.TryGetValue<string>(out var text) ? text : "";
                conversations.Add((id, title));
            }
        }

        _model.SetConversations(_instance, conversations);

        foreach (var (id, _) in conversations.Take(MaxSubscriptions))
        {
            await AttachAsync(id, cancellationToken).ConfigureAwait(false);
        }

        // 连接的生命周期就是读循环的生命周期：它返回说明 IDE 那边断了。
        await readLoop.ConfigureAwait(false);

        throw new IOException("IDE 关闭了连接");
    }

    private async Task ReadLoopAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null) return;
            if (line.Length == 0) continue;
            OnLine(line);
        }
    }

    public async Task AttachAsync(string conversationId, CancellationToken cancellationToken = default)
    {
        var snapshot = await RequestAsync("conversation/attach", new JsonObject { ["conversationId"] = conversationId },
            TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);

        _subscribed.Add(conversationId);

        // 附带的历史消息先灌进模型。
        if (snapshot?["snapshot"]?["messages"] is JsonArray messages)
        {
            // 历史条数记一行就够了：attach 只给几条时，界面上就只会看到几条。
            AppLog.Info("attach", $"conv={conversationId} history={messages.Count}");

            foreach (var message in messages)
            {
                ApplyMessage(conversationId, message);
            }
        }
        else
        {
            AppLog.Info("attach", $"conv={conversationId} 没有 snapshot.messages（连接可能被拒）");
        }

        if (snapshot?["snapshot"]?["state"] is JsonObject state)
        {
            ApplyState(conversationId, state);
        }
    }

    // ------------------------------------------------------------------ 发命令

    /// <summary>
    /// 出站报文用不转义的序列化：默认编码器会把中文和 &lt; 写成 \uXXXX，
    /// 虽然协议上等价、IDE 也能正确解码，但日志和抓包里会变成一堆转义串，排查时看不出内容。
    /// </summary>
    private static readonly System.Text.Json.JsonSerializerOptions OutboundJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>自检用：与出站报文完全相同的序列化选项。</summary>
    internal static System.Text.Json.JsonSerializerOptions OutboundJsonForCheck => OutboundJson;

    public async Task PromptAsync(string conversationId, string text, CancellationToken cancellationToken = default)
    {
        await EnsureAttachedAsync(conversationId, cancellationToken).ConfigureAwait(false);

        await RequestAsync("prompt/submit", new JsonObject
        {
            ["conversationId"] = conversationId,
            ["prompt"] = text
        }, TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
    }

    public async Task RespondAsync(string conversationId, string requestId, string optionId, CancellationToken cancellationToken = default)
    {
        await EnsureAttachedAsync(conversationId, cancellationToken).ConfigureAwait(false);

        await RequestAsync("permission/respond", new JsonObject
        {
            ["conversationId"] = conversationId,
            ["requestId"] = requestId,
            ["optionId"] = optionId
        }, TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
    }

    public async Task CancelAsync(string conversationId, CancellationToken cancellationToken = default)
    {
        await EnsureAttachedAsync(conversationId, cancellationToken).ConfigureAwait(false);

        await RequestAsync("prompt/cancel", new JsonObject { ["conversationId"] = conversationId },
            TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
    }

    private async Task EnsureAttachedAsync(string conversationId, CancellationToken cancellationToken)
    {
        if (_subscribed.Contains(conversationId)) return;
        await AttachAsync(conversationId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<JsonNode?> RequestAsync(string method, JsonObject parameters, TimeSpan timeout, CancellationToken cancellationToken)
    {        var writer = _writer ?? throw new IOException("还没有连上 IDE");
        var id = Interlocked.Increment(ref _nextId);
        var completion = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_pending) _pending[id] = completion;

        var frame = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters
        };

        try
        {
            await writer.WriteAsync(frame.ToJsonString(OutboundJson) + "\n").ConfigureAwait(false);
        }
        catch (Exception error)
        {
            lock (_pending) _pending.Remove(id);
            throw new IOException("写入 IDE 失败：" + error.Message, error);
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);

        try
        {
            return await completion.Task.WaitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"{method} 超时");
        }
        finally
        {
            lock (_pending) _pending.Remove(id);
        }
    }

    // ------------------------------------------------------------------ 收推送

    private void OnLine(string line)
    {
        JsonNode? frame;

        try
        {
            frame = JsonNode.Parse(line);
        }
        catch (JsonException)
        {
            return;
        }

        if (frame is null) return;

        // 有 id 的：某个请求的结果或错误。
        if (frame["id"] is JsonValue idValue && TryLong(idValue, out var id))
        {
            TaskCompletionSource<JsonNode?>? completion;

            lock (_pending)
            {
                _pending.TryGetValue(id, out completion);
                _pending.Remove(id);
            }

            if (completion is null) return;

            if (frame["error"] is JsonObject error)
            {
                var message = error["message"]?.GetValue<string>() ?? "未知错误";
                completion.TrySetException(new InvalidOperationException(message));
            }
            else
            {
                completion.TrySetResult(frame["result"]);
            }

            return;
        }

        var method = frame["method"]?.GetValue<string>();

        if (method is null || frame["params"] is not JsonObject parameters) return;

        var conversationId = parameters["conversationId"]?.GetValue<string>();
        if (string.IsNullOrEmpty(conversationId)) return;

        switch (method)
        {
            case "conversation/messages":
                ApplyDelta(conversationId, parameters);
                break;

            case "conversation/state":
                if (parameters["state"] is JsonObject state) ApplyState(conversationId, state);
                break;
        }
    }

    private void ApplyDelta(string conversationId, JsonObject parameters)
    {
        // reset：订阅方要整体重放（IDE 判断 epoch 变了）。
        if (parameters["reset"]?.GetValue<bool>() == true)
        {
            var replay = (parameters["ops"] as JsonArray)?.Count ?? 0;
            AppLog.Info("reset", $"conv={conversationId} 清空后重放 ops={replay}");
            _model.ClearMessages(_instance, conversationId);
        }

        if (parameters["ops"] is JsonArray ops)
        {
            foreach (var op in ops)
            {
                if (op is null) continue;

                switch (op["type"]?.GetValue<string>())
                {
                    case "upsert" when op["message"] is JsonObject message:
                        ApplyMessage(conversationId, message);
                        break;

                    case "remove" when op["id"]?.GetValue<string>() is { Length: > 0 } removed:
                        _model.RemoveMessage(_instance, conversationId, removed);
                        break;
                }
            }
        }

        if (parameters["state"] is JsonObject state) ApplyState(conversationId, state);
    }

    private void ApplyMessage(string conversationId, JsonNode? node)
    {
        if (node is not JsonObject message) return;

        var id = message["id"]?.GetValue<string>();
        if (string.IsNullOrEmpty(id)) return;

        var role = message["messageType"]?.GetValue<string>() ?? "assistant";
        var parts = MessageParts.Parse(message["content"]);
        var streaming = role == "assistant" && (message["pending"]?.GetValue<bool>() ?? false);

        // 正文用摊平文本保存（dump/自检用），界面按 parts 渲染。
        _model.UpsertMessage(_instance, conversationId, id, role, MessageParts.Flatten(parts), streaming, parts);
    }


    private void ApplyState(string conversationId, JsonObject state)
    {
        var activity = state["activityState"]?.GetValue<string>() ?? "unknown";
        var inflight = state["hasInflight"]?.GetValue<bool>() ?? false;
        var pending = new List<ApprovalSnapshot>();

        if (state["pendingPermissions"] is JsonArray permissions)
        {
            foreach (var permission in permissions)
            {
                if (permission is not JsonObject card) continue;

                var requestId = card["requestId"]?.GetValue<string>();
                if (string.IsNullOrEmpty(requestId)) continue;

                var title = card["title"]?.GetValue<string>() ?? "需要确认";
                var options = new List<OptionSnapshot>();

                if (card["options"] is JsonArray list)
                {
                    foreach (var option in list)
                    {
                        if (option is not JsonObject choice) continue;
                        var optionId = choice["id"]?.GetValue<string>();
                        if (string.IsNullOrEmpty(optionId)) continue;

                        options.Add(new OptionSnapshot(
                            optionId,
                            choice["label"]?.GetValue<string>() ?? optionId,
                            choice["kind"]?.GetValue<string>()));
                    }
                }

                pending.Add(new ApprovalSnapshot(requestId, title, options));
            }
        }

        _model.ApplyState(_instance, conversationId, activity, inflight, pending, ParseQuestions(state));
    }

    /// <summary>
    /// 解析 IDE 的提问卡片。协议形状：
    /// <c>pendingQuestion = { requestId, title?, questions: [{ id, question, options: string[], multiSelect? }] }</c>。
    ///
    /// 注意 <c>options</c> 是**纯字符串数组**（IDE 侧就是这么过滤的），不是 {id,label} 对象；
    /// 回答时也原样回这些字符串。
    /// </summary>
    internal static List<QuestionSnapshot> ParseQuestions(JsonObject state)
    {
        var result = new List<QuestionSnapshot>();

        if (state["pendingQuestion"] is not JsonObject card) return result;

        var requestId = card["requestId"]?.GetValue<string>();
        if (string.IsNullOrEmpty(requestId)) return result;

        var items = new List<QuestionItemSnapshot>();

        if (card["questions"] is JsonArray questions)
        {
            var index = 0;

            foreach (var node in questions)
            {
                if (node is not JsonObject question) continue;

                var text = question["question"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(text)) continue;

                // id 缺失时按位置补一个，否则界面无法把答案对回去。
                var id = question["id"]?.GetValue<string>();
                if (string.IsNullOrEmpty(id)) id = $"q-{index}";

                var options = new List<QuestionOptionSnapshot>();

                if (question["options"] is JsonArray list)
                {
                    foreach (var option in list)
                    {
                        // 只收字符串：这是 IDE 侧同一套规则。
                        if (option is not JsonValue value || !value.TryGetValue<string>(out var label)) continue;
                        if (string.IsNullOrEmpty(label)) continue;

                        options.Add(new QuestionOptionSnapshot(label));
                    }
                }

                items.Add(new QuestionItemSnapshot(
                    id,
                    text.Trim(),
                    options,
                    question["multiSelect"]?.GetValue<bool>() ?? false));

                index++;
            }
        }

        if (items.Count > 0)
        {
            result.Add(new QuestionSnapshot(
                requestId,
                card["title"]?.GetValue<string>() ?? "需要选择",
                items));
        }

        return result;
    }

    /// <summary>
    /// 回答提问。<paramref name="answers"/> 形如 <c>{ "问题id": "选项字符串" }</c>，
    /// 多选时值是字符串数组；自由输入时值是用户敲的文字。
    /// </summary>
    public async Task AnswerAsync(
        string conversationId,
        string requestId,
        IReadOnlyDictionary<string, object> answers,
        CancellationToken cancellationToken = default)
    {
        await EnsureAttachedAsync(conversationId, cancellationToken).ConfigureAwait(false);

        var payload = new JsonObject();

        foreach (var (key, value) in answers)
        {
            payload[key] = value switch
            {
                string single => JsonValue.Create(single),
                IEnumerable<string> many => new JsonArray([.. many.Select(item => (JsonNode?)JsonValue.Create(item))]),
                _ => JsonValue.Create(value.ToString())
            };
        }

        await RequestAsync("question/respond", new JsonObject
        {
            ["conversationId"] = conversationId,
            ["requestId"] = requestId,
            ["answers"] = payload
        }, TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
    }

    private static bool TryLong(JsonValue value, out long result)
    {
        if (value.TryGetValue(out result)) return true;

        if (value.TryGetValue(out string? text) && long.TryParse(text, out result)) return true;

        result = 0;
        return false;
    }

    // ------------------------------------------------------------------ 收尾

    private void ClosePipe()
    {
        IsConnected = false;

        try { _writer?.Dispose(); } catch (Exception) { }
        try { _pipe?.Dispose(); } catch (Exception) { }

        _writer = null;
        _pipe = null;
        _subscribed.Clear();

        lock (_pending)
        {
            foreach (var completion in _pending.Values)
            {
                completion.TrySetException(new IOException("连接已断开"));
            }

            _pending.Clear();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        ClosePipe();

        if (_loop is not null)
        {
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (Exception) { }
        }

        _stop.Dispose();
    }
}
