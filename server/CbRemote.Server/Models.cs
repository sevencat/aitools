using System.Text.Json;
using System.Text.Json.Serialization;

namespace CbRemote.Server;

/// <summary>Hook 脚本附加的客户端信息。</summary>
public sealed class ClientInfo
{
    [JsonPropertyName("host")] public string? Host { get; set; }
    [JsonPropertyName("platform")] public string? Platform { get; set; }
    [JsonPropertyName("version")] public string? Version { get; set; }
    [JsonPropertyName("app")] public string? App { get; set; }
}

/// <summary>CodeBuddy Hooks 通过 stdin 传入的原始载荷（snake_case）。</summary>
public sealed class HookPayload
{
    [JsonPropertyName("session_id")] public string? SessionId { get; set; }
    [JsonPropertyName("transcript_path")] public string? TranscriptPath { get; set; }
    [JsonPropertyName("cwd")] public string? Cwd { get; set; }
    [JsonPropertyName("hook_event_name")] public string? HookEventName { get; set; }
    [JsonPropertyName("tool_name")] public string? ToolName { get; set; }
    [JsonPropertyName("tool_input")] public JsonElement? ToolInput { get; set; }
    [JsonPropertyName("tool_response")] public JsonElement? ToolResponse { get; set; }
    [JsonPropertyName("prompt")] public string? Prompt { get; set; }
    [JsonPropertyName("source")] public string? Source { get; set; }
    [JsonPropertyName("reason")] public string? Reason { get; set; }
    [JsonPropertyName("trigger")] public string? Trigger { get; set; }
    [JsonPropertyName("custom_instructions")] public string? CustomInstructions { get; set; }
    [JsonPropertyName("stop_hook_active")] public bool? StopHookActive { get; set; }
    [JsonPropertyName("client")] public ClientInfo? Client { get; set; }
}

/// <summary>一个 CodeBuddy 会话（工作区）的概要信息。</summary>
public sealed class SessionInfo
{
    public string Id { get; set; } = "";
    public string? Cwd { get; set; }
    public string? Host { get; set; }
    public string? Platform { get; set; }
    public string? TranscriptPath { get; set; }
    public string Status { get; set; } = "active";
    public string? LastSummary { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public int EventCount { get; set; }

    public SessionInfo Copy() => new()
    {
        Id = Id,
        Cwd = Cwd,
        Host = Host,
        Platform = Platform,
        TranscriptPath = TranscriptPath,
        Status = Status,
        LastSummary = LastSummary,
        StartedAt = StartedAt,
        LastSeenAt = LastSeenAt,
        EventCount = EventCount
    };
}

/// <summary>时间线上的一条事件。</summary>
public sealed class SessionEvent
{
    public long Id { get; set; }
    public string SessionId { get; set; } = "";
    public string Type { get; set; } = "";
    public string? Category { get; set; }
    public string? ToolName { get; set; }
    public string? Title { get; set; }
    public string? Summary { get; set; }
    public string? Content { get; set; }
    public string? FilePath { get; set; }
    public string? Diff { get; set; }
    public string? Output { get; set; }
    public string? Body { get; set; }
    public string? ApprovalId { get; set; }
    public int Additions { get; set; }
    public int Deletions { get; set; }
    public DateTimeOffset At { get; set; }
    public string? Cwd { get; set; }
    public string? Host { get; set; }
}

/// <summary>远程审批请求。</summary>
public sealed class ApprovalRequest
{
    public string Id { get; set; } = "";
    public string SessionId { get; set; } = "";
    public string? ToolName { get; set; }
    public string? FilePath { get; set; }
    public string? Summary { get; set; }
    public string? Cwd { get; set; }
    public string? Host { get; set; }
    public string? Level { get; set; }
    public List<string> Reasons { get; set; } = new();

    /// <summary>审批时展示的内容：diff、命令或 JSON。</summary>
    public string? Detail { get; set; }
    public string? DetailKind { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>pending / approved / denied / expired。</summary>
    public string Status { get; set; } = "pending";
    public string? DecisionReason { get; set; }
    public string? DecidedBy { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
}

public sealed class DecideRequest
{
    public bool Approve { get; set; }
    public string? Reason { get; set; }
}

public sealed class InstructRequest
{
    public string? Text { get; set; }
}

public sealed class ModeRequest
{
    public string? Mode { get; set; }
}

public sealed class ClearRequest
{
    public bool? Confirm { get; set; }
}
