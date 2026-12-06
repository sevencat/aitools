using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Octopus.Remote.Protocol;

namespace Octopus.CodeBuddyProxy;

/// <summary>一条对话消息（IDE 的原始形状已由 ide-signal 归一化）。</summary>
public sealed record IdeMessage(string Id, string Role, string Content);

/// <summary>一个待审批权限。</summary>
public sealed record IdeApproval(string RequestId, string? Title, IReadOnlyList<IdeOption> Options);

/// <summary>审批可选项；Kind 是 ACP 的 allow_once / allow_always / reject_once / reject_always。</summary>
public sealed record IdeOption(string Id, string Label, string? Kind);

/// <summary>IDE 当前状态。</summary>
public sealed record IdeState(
    bool Connected,
    string? ConversationId,
    string? Cwd,
    string Activity,
    bool HasInflight,
    IReadOnlyList<IdeApproval> Pending)
{
    public static readonly IdeState Offline = new(false, null, null, "unknown", false, []);
}

/// <summary>
/// 与 ide-bridge/ide-signal.mjs 的控制口通信。代理不直接碰命名管道：
/// 那条管道上的令牌和 JSON-RPC 由 ide-signal 负责，这里只当普通 HTTP 客户端。
/// </summary>
public sealed class IdeBridgeClient : IDisposable
{
    private readonly HttpClient _http;

    public IdeBridgeClient(Uri baseAddress)
    {
        BaseAddress = baseAddress;
        _http = new HttpClient { BaseAddress = baseAddress, Timeout = TimeSpan.FromSeconds(30) };
    }

    public Uri BaseAddress { get; }

    /// <summary>等 ide-signal 报告已连上 IDE。</summary>
    public async Task WaitForReadyAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;

        while (DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                var state = await GetStateAsync(cancellationToken).ConfigureAwait(false);
                if (state.Connected) return;
            }
            catch (HttpRequestException)
            {
                // 守护进程还没起来。
            }

            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        }

        throw new TimeoutException($"等不到 {BaseAddress} 上的 IDE 连接。先启动 node ide-bridge/ide-signal.mjs。");
    }

    public async Task<IdeState> GetStateAsync(CancellationToken cancellationToken = default)
    {
        var node = await GetAsync("api/state", cancellationToken).ConfigureAwait(false);
        if (node is null) return IdeState.Offline;

        var pending = new List<IdeApproval>();

        if (node["pendingPermissions"] is JsonArray permissions)
        {
            foreach (var item in permissions)
            {
                if (item is not JsonObject permission) continue;

                var options = new List<IdeOption>();
                if (permission["options"] is JsonArray list)
                {
                    foreach (var option in list)
                    {
                        if (option is not JsonObject value) continue;
                        var id = Text(value, "id");
                        if (string.IsNullOrEmpty(id)) continue;
                        options.Add(new IdeOption(id, Text(value, "label") ?? id, Text(value, "kind")));
                    }
                }

                var requestId = Text(permission, "requestId");
                if (!string.IsNullOrEmpty(requestId))
                {
                    pending.Add(new IdeApproval(requestId, Text(permission, "title"), options));
                }
            }
        }

        return new IdeState(
            node["connected"]?.GetValue<bool>() ?? false,
            Text(node, "conversationId"),
            node["instance"] is JsonObject instance ? Text(instance, "cwd") : null,
            Text(node, "activity") ?? "unknown",
            node["hasInflight"]?.GetValue<bool>() ?? false,
            pending);
    }

    public async Task<IReadOnlyList<IdeMessage>> GetTranscriptAsync(CancellationToken cancellationToken = default)
    {
        var node = await GetAsync("api/transcript", cancellationToken).ConfigureAwait(false);
        var messages = new List<IdeMessage>();

        if (node?["messages"] is JsonArray list)
        {
            foreach (var item in list)
            {
                if (item is not JsonObject message) continue;
                var id = Text(message, "id");
                if (string.IsNullOrEmpty(id)) continue;
                messages.Add(new IdeMessage(id, Text(message, "role") ?? "assistant", Text(message, "content") ?? ""));
            }
        }

        return messages;
    }

    public async Task<IReadOnlyList<(string Id, string Title)>> GetConversationsAsync(CancellationToken cancellationToken = default)
    {
        var node = await GetAsync("api/conversations", cancellationToken).ConfigureAwait(false);
        var found = new List<(string, string)>();

        var list = node?["conversations"] as JsonArray;
        if (list is null) return found;

        foreach (var item in list)
        {
            if (item is not JsonObject conversation) continue;
            var id = Text(conversation, "conversationId");
            if (string.IsNullOrEmpty(id)) continue;
            found.Add((id, Text(conversation, "title") ?? ""));
        }

        return found;
    }

    public Task AttachAsync(string conversationId, CancellationToken cancellationToken = default)
        => PostAsync("api/attach", new { conversationId }, cancellationToken);

    public Task PromptAsync(string text, CancellationToken cancellationToken = default)
        => PostAsync("api/prompt", new { prompt = text }, cancellationToken);

    public Task RespondAsync(string requestId, string optionId, CancellationToken cancellationToken = default)
        => PostAsync("api/respond", new { requestId, optionId }, cancellationToken);

    public Task CancelAsync(CancellationToken cancellationToken = default)
        => PostAsync("api/cancel", new { }, cancellationToken);

    public void Dispose() => _http.Dispose();

    private async Task<JsonNode?> GetAsync(string path, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(path, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw new RemoteException(RemoteProtocol.InternalError, $"IDE 桥接返回 {(int)response.StatusCode}（{path}）：{text}");
        }

        return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
    }

    private async Task PostAsync(string path, object body, CancellationToken cancellationToken)
    {
        using var response = await _http.PostAsJsonAsync(path, body, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw new RemoteException(RemoteProtocol.InternalError, $"IDE 桥接返回 {(int)response.StatusCode}（{path}）：{text}");
        }
    }

    private static string? Text(JsonNode? node, string name)
        => node?[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
