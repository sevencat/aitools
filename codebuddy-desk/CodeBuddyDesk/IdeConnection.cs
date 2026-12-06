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
            foreach (var message in messages)
            {
                ApplyMessage(conversationId, message);
            }
        }

        if (snapshot?["snapshot"]?["state"] is JsonObject state)
        {
            ApplyState(conversationId, state);
        }
    }

    // ------------------------------------------------------------------ 发命令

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
    {
        var writer = _writer ?? throw new IOException("还没有连上 IDE");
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
            await writer.WriteAsync(frame.ToJsonString() + "\n").ConfigureAwait(false);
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
        var text = NormalizeContent(message["content"]);
        var streaming = role == "assistant" && (message["pending"]?.GetValue<bool>() ?? false);

        _model.UpsertMessage(_instance, conversationId, id, role, text, streaming);
    }

    /// <summary>
    /// content 有两种：字符串，或 [{type:"text"|"reasoning",text} | {type:"tool-call",tool:{name,args,status}}]。
    /// 后者拼成便于阅读的文本，工具调用单独成行。
    /// </summary>
    private static string NormalizeContent(JsonNode? content)
    {
        if (content is JsonValue value)
        {
            return value.TryGetValue<string>(out var text) ? text : content.ToJsonString();
        }

        if (content is not JsonArray parts) return "";

        var builder = new StringBuilder();

        foreach (var part in parts)
        {
            if (part is not JsonObject block) continue;

            switch (block["type"]?.GetValue<string>())
            {
                case "text":
                case "reasoning":
                    if (block["text"]?.GetValue<string>() is { Length: > 0 } body)
                    {
                        if (builder.Length > 0) builder.Append('\n');
                        builder.Append(body);
                    }
                    break;

                case "tool-call" when block["tool"] is JsonObject tool:
                {
                    var name = tool["name"]?.GetValue<string>() ?? tool["title"]?.GetValue<string>() ?? "tool";
                    var status = tool["status"]?.GetValue<string>();

                    if (builder.Length > 0) builder.Append('\n');
                    builder.Append("[tool] ").Append(name);
                    if (!string.IsNullOrEmpty(status)) builder.Append(" (").Append(status).Append(')');

                    // 把参数摊成 key: value 的普通文本，不塞 JSON：
                    // JSON 序列化会把 <、"、换行和中文都转义成 \u003C 之类，手机端看到的就是乱码一样的转义串。
                    if (tool["args"] is JsonObject arguments && arguments.Count > 0)
                    {
                        builder.Append('\n').Append(DescribeArguments(arguments));
                    }

                    break;
                }
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// 参数摊成 <c>  key: value</c> 的多行文本。字符串原样输出（不转义），多行值换到下一行缩进显示。
    /// 单个值超过 <paramref name="maxChars"/> 就截断——工具参数里的文件内容可能很长。
    /// </summary>
    private static string DescribeArguments(JsonObject arguments, int maxChars = 700)
    {
        var builder = new StringBuilder();
        var used = 0;

        foreach (var (key, value) in arguments)
        {
            if (used >= maxChars)
            {
                builder.Append("\n  …（参数过多，已截断）");
                break;
            }

            var text = value switch
            {
                null => "",
                JsonValue scalar when scalar.TryGetValue<string>(out var plain) => plain,
                _ => value.ToJsonString(RelaxedJson)
            };

            text = text.Replace("\r\n", "\n");
            var multiLine = text.Contains('\n');

            if (multiLine)
            {
                builder.Append("\n  ").Append(key).Append(':').Append('\n');
                foreach (var line in text.Split('\n'))
                {
                    if (used >= maxChars)
                    {
                        builder.Append("\n    …");
                        break;
                    }

                    builder.Append("    ").Append(line).Append('\n');
                    used += line.Length + 1;
                }
            }
            else
            {
                builder.Append("\n  ").Append(key).Append(": ").Append(text);
                used += text.Length + key.Length + 3;
            }
        }

        return builder.ToString();
    }

    /// <summary>非字符串值（嵌套对象/数组）转文本时用这个：不转义 &lt;、&gt;、&amp;、引号和中文。</summary>
    private static readonly JsonSerializerOptions RelaxedJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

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

        _model.ApplyState(_instance, conversationId, activity, inflight, pending);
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
