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
    private readonly Action<string, string, string>? _chatLogSink;
    private readonly Action<IdeInstance, string>? _errorRelaySink;
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<long, TaskCompletionSource<JsonNode?>> _pending = new();
    private readonly HashSet<string> _subscribed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _lastStateErrors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _lastStateRaw = new(StringComparer.Ordinal);

    private NamedPipeClientStream? _pipe;
    private StreamWriter? _writer;
    private long _nextId;
    private Task? _loop;

    private int _refreshCount;

    /// <summary>
    /// 连续「没反应」的次数：连接失败、或已连上但会话列表反复超时。
    /// 成功一次就清零，所以偶发的重写文件、短暂繁忙都不会被误判。
    /// </summary>
    private int _stalls;

    /// <summary>
    /// 连续失败到这个数就判定实例已经死了，主动关掉，不再每 3 秒白试一次。
    /// 已连上的实例一轮约 13 秒（5 秒间隔 + 8 秒超时），5 次约一分钟；
    /// 连不上的一轮 3 秒再加重试等待，5 次也在半分钟左右——正常 IDE 不该卡这么久。
    /// </summary>
    private const int StallLimit = 5;

    /// <summary>实例是刚写出来的（IDE 正在启动）时先不判死，避免把慢启动的窗口当成僵尸。</summary>
    private static readonly TimeSpan FreshGrace = TimeSpan.FromMinutes(2);

    public IdeConnection(
        IdeInstance instance,
        DeskModel model,
        Action<string, string, string>? chatLogSink = null,
        Action<IdeInstance, string>? errorRelaySink = null)
    {
        _instance = instance;
        _model = model;
        _chatLogSink = chatLogSink;
        _errorRelaySink = errorRelaySink;
    }

    public IdeInstance Instance => _instance;

    public bool IsConnected { get; private set; }

    /// <summary>
    /// 已经判定为没反应、不会再重连。界面据此把标签页彻底清掉——
    /// 留着只会是一个永远「未连接」的空页，用户点进去什么都没有。
    /// </summary>
    public bool IsUnresponsive { get; private set; }

    /// <summary>自检用：当前连续失败次数。</summary>
    public int StallCount => Volatile.Read(ref _stalls);

    /// <summary>
    /// 成功拉过几次会话列表。自检用来确认「定期刷新确实在跑」——
    /// 正常运行时只有数量变化才写日志，所以光看日志证明不了循环活着。
    /// </summary>
    public int ConversationRefreshCount => Volatile.Read(ref _refreshCount);

    public void Start() => _loop ??= Task.Run(() => RunAsync(_stop.Token));

    /// <summary>收到有效回应（握手成功、列表拉回来）就说明实例还活着，失败计数清零。</summary>
    private void NoteAlive() => Interlocked.Exchange(ref _stalls, 0);

    /// <summary>
    /// 记一次「没反应」。连续到 <see cref="StallLimit"/> 就判定实例已经死了：
    /// 标记 <see cref="IsUnresponsive"/> 并取消整条连接，界面下一轮扫描会连标签一起清掉。
    ///
    /// 之所以要这条：进程活着但管道早就僵了（IDE 卡死、令牌失效后一直连不上）的实例，
    /// 否则会永远挂在界面上显示「未连接」，每 3 秒还白试一次重连。
    /// </summary>
    /// <returns>true 表示已经放弃，调用方应结束循环。</returns>
    private bool NoteStall(string reason)
    {
        // 实例文件刚写出来说明 IDE 可能正在启动，先给它两分钟，别把慢启动的窗口判死。
        if (DateTimeOffset.Now - _instance.UpdatedAt < FreshGrace) return false;

        var count = Interlocked.Increment(ref _stalls);
        if (count < StallLimit) return false;

        IsUnresponsive = true;
        IsConnected = false;
        _model.MarkConnected(_instance, false, $"长时间无响应（{reason} ×{count}），已关闭");

        AppLog.Info("give-up", $"实例长时间无响应，主动关闭 pid={_instance.Pid} 连续失败={count} 原因={reason} cwd={_instance.Cwd}");

        // 取消整条连接：读循环会跟着退出，不会留下一个还在等回包的僵尸。
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }

        return true;
    }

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

                // 一直连不上就别再每 3 秒试一次了，交给界面把标签页清掉。
                if (NoteStall("连接失败")) return;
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
        NoteAlive();
        _model.MarkConnected(_instance, true);

        // 先拿一次会话列表，把已有的都订阅上。
        await RefreshConversationsAsync(cancellationToken).ConfigureAwait(false);

        // 连接存活期间定期刷新会话列表：运行中新开的会话 IDE 不会主动推给我们，
        // 「conversation/list」只在建连时拉一次的话，新会话永远不会出现在界面上。
        // 这个循环与读循环并发跑，读循环结束（IDE 那边断了）就一起停。
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var watchLoop = Task.Run(() => WatchConversationsAsync(lifetime.Token), lifetime.Token);

        try
        {
            // 连接的生命周期就是读循环的生命周期：它返回说明 IDE 那边断了。
            await readLoop.ConfigureAwait(false);
        }
        finally
        {
            lifetime.Cancel();

            // 等刷新循环退出（它发请求时带超时，所以这里不会卡很久）。
            try { await watchLoop.WaitAsync(TimeSpan.FromSeconds(12)).ConfigureAwait(false); }
            catch (Exception) { }
        }

        throw new IOException("IDE 关闭了连接");
    }

    /// <summary>
    /// 定期重新拉会话列表，把新出现的会话订阅上。间隔取 5 秒：
    /// 比实例扫描（3 秒）温和一些，而新建会话到出现在标签里最多也就差这么久。
    /// </summary>
    private async Task WatchConversationsAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                await RefreshConversationsAsync(cancellationToken).ConfigureAwait(false);

                // 列表能拉回来，说明 IDE 那边确实还在干活。
                NoteAlive();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                // 单次刷新失败不该结束循环：连接可能只是短暂繁忙。
                AppLog.Error($"conv-refresh[{_instance.Pid}]", error);

                // 但连续失败就是管道还在、IDE 已经不理人了：关掉重连也是白搭，直接放弃。
                if (NoteStall("会话列表刷新失败")) return;
            }
        }
    }

    /// <summary>一次拉取最多要多少个会话；同时作为「列表是否被截断」的判断依据。</summary>
    private const int ConversationListLimit = 20;

    /// <summary>
    /// 拉一次会话列表：更新标题、登记新会话、订阅还没订阅的、清掉已被 IDE 关闭的。
    ///
    /// 删除要谨慎：<c>conversation/list</c> 带 <c>limit</c>，会话多于 limit 个时更早的本来就不在返回里。
    /// 所以只有「返回数量小于 limit」才敢判断删除，否则会把界面上还看得见的旧会话误删。
    /// </summary>
    private async Task RefreshConversationsAsync(CancellationToken cancellationToken)
    {
        var list = await RequestAsync("conversation/list", new JsonObject { ["limit"] = ConversationListLimit },
            TimeSpan.FromSeconds(8), cancellationToken).ConfigureAwait(false);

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

        // 注意：这里不再因为「列表为空」就提前返回。
        // 关掉最后一个会话时列表正好是空的，提前返回就永远同步不到删除。
        Interlocked.Increment(ref _refreshCount);

        _model.SetConversations(_instance, conversations);

        // 只挑还没订阅的；到上限就放弃新的，绝不为此断开用户正在看的会话。
        var plan = ConversationSync.Plan(_subscribed, conversations, MaxSubscriptions, ConversationListLimit);

        foreach (var id in plan.Remove)
        {
            _subscribed.Remove(id);
            _model.RemoveConversation(_instance, id);

            // 退订也要告诉 IDE，否则这条管道的订阅名额一直被占着（上限只有 8 个）。
            // 用 None 而不是 _stop.Token：连接正在释放时那个令牌已经失效，会让 detach 白跑。
            AppLog.Run("conv-close", async () =>
            {
                try
                {
                    await RequestAsync("conversation/detach", new JsonObject { ["conversationId"] = id },
                        TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // detach 失败不影响本地清理。
                }
            });

        }

        // 一个会话都不剩：删完就结束，不用再走订阅。
        if (conversations.Count == 0) return;

        foreach (var (id, title) in plan.Attach)
        {
            try
            {
                await AttachAsync(id, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                // 一个会话订阅失败不该拖垮其它的。
                AppLog.Error($"attach-new[{_instance.Pid}]", error, $"conv={id}");
            }
        }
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
        PushChatLog(conversationId, "user-prompt", text);

        await EnsureAttachedAsync(conversationId, cancellationToken).ConfigureAwait(false);

        await RequestAsync("prompt/submit", new JsonObject
        {
            ["conversationId"] = conversationId,
            ["prompt"] = text
        }, TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
    }

    private void PushChatLog(string conversationId, string tag, string text, int maxChars = 4000)
    {
        if (_chatLogSink is null) return;

        try
        {
            _chatLogSink(SessionKeys.For(_instance), conversationId, tag + " " + Clip(text, maxChars));
        }
        catch (Exception)
        {
            // 调试日志绝不能影响消息处理。
        }
    }

    private static string Clip(string text, int max) =>
        string.IsNullOrEmpty(text) ? "" : text.Length <= max ? text : text[..max] + "…";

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

        // 报错消息的正文是空的，真正的内容在 error 里（IDE 侧 messageType="system" 那种）。
        // 不转成片段的话，界面会把它当空消息跳过，用户就只看到「对话停住了」。
        if (parts.Count == 0 && ParseError(message["error"]) is { Length: > 0 } failure)
        {
            parts = [new MessagePart(MessagePart.KindError, failure)];
        }

        // 抓包：原始 content + 解析出的片段同时落盘，显示歪了就能直接对照是哪一层的问题。
        MessageLog.Write(_instance.Pid, conversationId, id, role, message["content"], parts, streaming);

        var raw = message.ToJsonString(OutboundJson);
        PushChatLog(conversationId, $"{role}:{id}:{streaming}", Clip(raw, 4000));

        // 正文用摊平文本保存（dump/自检用），界面按 parts 渲染。
        // 同时把工具调用的完整参数存起来，审批卡片靠它显示「要跑什么命令 / 访问什么网址」。
        _model.UpsertMessage(
            _instance,
            conversationId,
            id,
            role,
            MessageParts.Flatten(parts),
            streaming,
            parts,
            MessageParts.ExtractToolDetails(message["content"]));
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

        var errorNode = state["error"];
        var errorText = ParseError(errorNode);

        if (errorNode is not null)
        {
            // 错误卡里的 Request ID / Trace ID 往往在 error.data 里，只记解析后的一句会丢掉这些字段。
            var rawError = errorNode.ToJsonString(OutboundJson);

            lock (_lastStateErrors)
            {
                if (!_lastStateErrors.TryGetValue(conversationId, out var previous) || previous != rawError)
                {
                    _lastStateErrors[conversationId] = rawError;
                    PushChatLog(conversationId, "state-error", rawError);
                    _errorRelaySink?.Invoke(_instance,
                        "会话进入错误状态，已停止自动继续。\n" +
                        (errorText is null ? "" : errorText + "\n") +
                        "原始信息：" + rawError);
                }
            }
        }
        else
        {
            lock (_lastStateErrors) _lastStateErrors.Remove(conversationId);
        }

        var questions = ParseQuestions(state);
        var rawState = state.ToJsonString(OutboundJson);

        lock (_lastStateRaw)
        {
            if (!_lastStateRaw.TryGetValue(conversationId, out var previous) || previous != rawState)
            {
                _lastStateRaw[conversationId] = rawState;
                PushChatLog(conversationId, "state",
                    $"activity={activity} inflight={inflight} pending={pending.Count} questions={questions.Count} error={errorText ?? ""}");
                PushChatLog(conversationId, "state-raw", rawState, maxChars: 16000);
            }
        }

        _model.ApplyState(_instance, conversationId, activity, inflight, pending, questions, errorText);
    }

    /// <summary>
    /// 解析 <c>state.error</c> 或消息上的 <c>error</c>。
    ///
    /// IDE 侧有两种形态，都要能读：
    ///   · 字符串（少数地方直接给一句话）；
    ///   · 对象 <c>{ code, message, requestId, traceId, data }</c>（IDE 内部 Iti() 造的就是这个形状）。
    /// 只取一句能看的说明，code 有值就附在后面 —— 上下文超限这类问题靠它区分。
    /// </summary>
    internal static string? ParseError(JsonNode? node)
    {
        if (node is null) return null;

        if (node is JsonValue scalar)
        {
            return scalar.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;
        }

        if (node is not JsonObject error) return null;

        var message = error["message"]?.GetValue<string>();

        if (string.IsNullOrWhiteSpace(message))
        {
            // 没有 message 就退到 data / 整体，总比什么都不显示强。
            message = error["data"]?.ToJsonString() ?? error.ToJsonString();
        }

        message = message?.Trim();
        if (string.IsNullOrWhiteSpace(message)) return null;

        var code = error["code"] is JsonValue codeNode && codeNode.TryGetValue<int>(out var number) ? number : (int?)null;

        return code is null or 0 ? message : $"{message}（code {code}）";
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
