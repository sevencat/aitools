using System.Text;
using System.Text.Json;

namespace CbRemote.Server;

/// <summary>CodeBuddy Hooks 的接收端。每个事件一个端点，输入是 hook stdin 的原始 JSON。</summary>
public static class HookEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapPost("/api/hooks/session-start", (HookPayload payload, EventStore store, ModeState mode, RemoteOptions options) =>
        {
            var session = store.Touch(payload, "active");
            store.Add(new SessionEvent
            {
                SessionId = session.Id,
                Type = "session.start",
                Category = "session",
                Title = "会话开始",
                Content = $"工作区：{session.Cwd ?? "未知"}\n来源：{payload.Source ?? "startup"}",
                Cwd = session.Cwd,
                Host = session.Host,
                Body = BodyOf(payload)
            });

            return Results.Json(new { ok = true, mode = mode.Current, approvalWaitSeconds = options.ApprovalWaitSeconds });
        });

        app.MapPost("/api/hooks/session-end", (HookPayload payload, EventStore store) =>
        {
            var session = store.Touch(payload, "ended");
            store.Add(new SessionEvent
            {
                SessionId = session.Id,
                Type = "session.end",
                Category = "session",
                Title = "会话结束",
                Content = payload.Reason,
                Cwd = session.Cwd,
                Host = session.Host,
                Body = BodyOf(payload)
            });

            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/hooks/pre-compact", (HookPayload payload, EventStore store) =>
        {
            var session = store.Touch(payload, "active");
            store.Add(new SessionEvent
            {
                SessionId = session.Id,
                Type = "compact",
                Category = "message",
                Title = "上下文压缩",
                Content = $"触发方式：{payload.Trigger ?? "auto"}\n{payload.CustomInstructions}",
                Cwd = session.Cwd,
                Host = session.Host,
                Body = BodyOf(payload)
            });

            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/hooks/pre-tool-use", PreToolUse);
        app.MapPost("/api/hooks/post-tool-use", PostToolUse);
        app.MapPost("/api/hooks/prompt", UserPromptSubmit);
        app.MapPost("/api/hooks/stop", Stop);

        app.MapPost("/api/hooks/event", (HookPayload payload, EventStore store) =>
        {
            var session = store.Touch(payload);
            store.Add(new SessionEvent
            {
                SessionId = session.Id,
                Type = "hook.event",
                Category = "message",
                Title = $"事件 {payload.HookEventName ?? "unknown"}",
                Cwd = session.Cwd,
                Host = session.Host,
                Body = BodyOf(payload)
            });

            return Results.Json(new { ok = true });
        });
    }

    private static async Task<IResult> PreToolUse(
        HookPayload payload,
        EventStore store,
        RiskPolicy policy,
        ModeState mode,
        SnapshotStore snapshots,
        DiffService diffs,
        ApprovalService approvals,
        RemoteOptions options,
        CancellationToken cancellationToken)
    {
        var session = store.Touch(payload, "active");
        var tool = payload.ToolName ?? "unknown";
        var cwd = WorkspaceOf(payload, session);
        var plan = policy.Evaluate(tool, payload.ToolInput, cwd, mode.Current);

        // 先记录执行前的内容，PostToolUse 才能给出可靠差异。
        if (plan.Kind == ToolKind.Write && plan.FilePath is not null)
        {
            snapshots.Capture(session.Id, plan.FilePath);
        }

        var preview = plan.Kind == ToolKind.Write ? diffs.BuildPreview(plan) : null;

        if (plan.Kind is ToolKind.Write or ToolKind.Bash)
        {
            var (additions, deletions) = DiffService.Stats(preview);
            store.Add(new SessionEvent
            {
                SessionId = session.Id,
                Type = "tool.pre",
                Category = plan.Category,
                ToolName = tool,
                Title = plan.Summary,
                Summary = plan.Kind == ToolKind.Bash ? plan.Command : null,
                FilePath = plan.RelativePath,
                Diff = preview,
                Additions = additions,
                Deletions = deletions,
                ApprovalId = null,
                Cwd = cwd,
                Host = session.Host,
                Body = BodyOf(payload)
            });
        }

        if (!plan.Intercepted)
        {
            // 不输出任何决定，保留 IDE 原本的权限逻辑。
            return Results.Json(new { intercepted = false, decision = "pass" });
        }

        var detail = plan.Kind switch
        {
            ToolKind.Bash => plan.Command,
            ToolKind.Write => preview ?? JsonHelpers.Pretty(plan.Input),
            _ => JsonHelpers.Pretty(plan.Input)
        };

        var detailKind = plan.Kind == ToolKind.Bash ? "command" : preview is not null ? "diff" : "json";

        var request = new ApprovalRequest
        {
            Id = Guid.NewGuid().ToString("n")[..12],
            SessionId = session.Id,
            ToolName = tool,
            FilePath = plan.RelativePath,
            Summary = plan.Summary,
            Cwd = cwd,
            Host = session.Host,
            Level = plan.Level,
            Reasons = plan.Reasons,
            Detail = detail,
            DetailKind = detailKind,
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(options.ApprovalWaitSeconds)
        };

        var outcome = await approvals.ReviewAsync(request, cancellationToken);

        var decision = outcome.Kind switch
        {
            DecisionKind.Approved => "allow",
            DecisionKind.Denied => "deny",
            _ => "ask"
        };

        var reason = outcome.Kind switch
        {
            DecisionKind.Approved => request.DecisionReason ?? "远程审阅者已通过",
            DecisionKind.Denied => request.DecisionReason ?? "远程审阅者拒绝了该操作",
            _ => request.DecisionReason
        };

        return Results.Json(new
        {
            intercepted = true,
            decision,
            reason,
            approvalId = request.Id,
            mode = mode.Current
        });
    }

    private static IResult PostToolUse(
        HookPayload payload,
        EventStore store,
        RiskPolicy policy,
        DiffService diffs)
    {
        var session = store.Touch(payload, "active");
        var tool = payload.ToolName ?? "unknown";
        var cwd = WorkspaceOf(payload, session);

        // 这里只需要分类，不参与拦截。
        var plan = policy.Evaluate(tool, payload.ToolInput, cwd, "off");

        string? diff = null;
        if (plan.Kind == ToolKind.Write && plan.FilePath is not null)
        {
            var label = plan.RelativePath ?? Path.GetFileName(plan.FilePath);
            diff = diffs.BuildFromSnapshot(session.Id, plan.FilePath, label);
        }

        if (plan.Kind is ToolKind.Write or ToolKind.Bash)
        {
            var (output, exitCode) = FormatToolResponse(payload.ToolResponse);
            var (additions, deletions) = DiffService.Stats(diff);

            string? summary;
            if (plan.Kind == ToolKind.Bash)
            {
                summary = exitCode is null ? null : $"exit {exitCode}";
            }
            else
            {
                summary = diff is null ? "无改动" : $"+{additions} −{deletions}";
            }

            store.Add(new SessionEvent
            {
                SessionId = session.Id,
                Type = "tool.post",
                Category = plan.Category,
                ToolName = tool,
                Title = plan.Summary,
                Summary = summary,
                FilePath = plan.RelativePath,
                Diff = diff,
                Output = output,
                Additions = additions,
                Deletions = deletions,
                Cwd = cwd,
                Host = session.Host,
                Body = BodyOf(payload)
            });
        }

        return Results.Json(new { ok = true });
    }

    private static IResult UserPromptSubmit(
        HookPayload payload,
        EventStore store,
        FeedbackQueue feedback)
    {
        var session = store.Touch(payload, "active");
        var prompt = JsonHelpers.Truncate(payload.Prompt, 12000);

        store.Add(new SessionEvent
        {
            SessionId = session.Id,
            Type = "prompt",
            Category = "message",
            Title = "用户消息",
            Summary = Compact(prompt, 200),
            Content = prompt,
            Cwd = session.Cwd,
            Host = session.Host,
            Body = BodyOf(payload)
        });

        var queued = feedback.TryTake(session.Id);
        if (!string.IsNullOrWhiteSpace(queued))
        {
            store.Add(new SessionEvent
            {
                SessionId = session.Id,
                Type = "remote.instruction",
                Category = "message",
                Title = "远程意见已注入",
                Summary = Compact(queued, 200),
                Content = queued,
                Cwd = session.Cwd,
                Host = session.Host
            });

            return Results.Json(new { context = $"远程审阅者备注：\n{queued}" });
        }

        return Results.Json(new { ok = true });
    }

    private static IResult Stop(
        HookPayload payload,
        EventStore store,
        FeedbackQueue feedback)
    {
        var session = store.Touch(payload, "active");
        var hookActive = payload.StopHookActive == true;

        store.Add(new SessionEvent
        {
            SessionId = session.Id,
            Type = "stop",
            Category = "message",
            Title = "AI 结束回复",
            Content = hookActive ? "stop hook 已激活，跳过远程意见注入以避免死循环" : null,
            Cwd = session.Cwd,
            Host = session.Host
        });

        if (hookActive)
        {
            return Results.Json(new { action = "stop" });
        }

        var queued = feedback.TryTake(session.Id);
        if (string.IsNullOrWhiteSpace(queued))
        {
            return Results.Json(new { action = "stop" });
        }

        store.Add(new SessionEvent
        {
            SessionId = session.Id,
            Type = "remote.instruction",
            Category = "message",
            Title = "远程意见已注入",
            Summary = Compact(queued, 200),
            Content = queued,
            Cwd = session.Cwd,
            Host = session.Host
        });

        return Results.Json(new
        {
            action = "continue",
            feedback = $"远程审阅者要求你继续处理（完成后再结束）：\n{queued}"
        });
    }

    private static (string? Output, int? ExitCode) FormatToolResponse(JsonElement? response)
    {
        if (response is null)
        {
            return (null, null);
        }

        var value = response.Value;

        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return (null, null);
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            return (JsonHelpers.Truncate(value.GetString(), 120_000), null);
        }

        if (value.ValueKind != JsonValueKind.Object)
        {
            return (JsonHelpers.Truncate(value.ToString(), 20_000), null);
        }

        var stdout = JsonHelpers.Str(value, "stdout", "stdOut", "output", "std_output");
        var stderr = JsonHelpers.Str(value, "stderr", "stdErr", "error", "errors");
        var exitCode = JsonHelpers.Int(value, "exitCode", "exit_code", "code", "status");

        var sb = new StringBuilder();
        if (exitCode is not null)
        {
            sb.Append("exit ").Append(exitCode).Append('\n');
        }

        if (!string.IsNullOrEmpty(stdout))
        {
            sb.Append(stdout);
            if (!stdout.EndsWith('\n'))
            {
                sb.Append('\n');
            }
        }

        if (!string.IsNullOrEmpty(stderr))
        {
            sb.Append("--- stderr ---\n").Append(stderr);
            if (!stderr.EndsWith('\n'))
            {
                sb.Append('\n');
            }
        }

        if (sb.Length == 0)
        {
            var raw = JsonSerializer.Serialize(value, JsonDefaults.Web);
            return (JsonHelpers.Truncate(raw, 8000), exitCode);
        }

        return (JsonHelpers.Truncate(sb.ToString(), 120_000), exitCode);
    }

    private static string WorkspaceOf(HookPayload payload, SessionInfo session)
        => string.IsNullOrWhiteSpace(payload.Cwd)
            ? session.Cwd ?? Environment.CurrentDirectory
            : payload.Cwd!;

    private static string? BodyOf(HookPayload payload)
    {
        try
        {
            var json = JsonSerializer.Serialize(payload, JsonDefaults.Web);
            return JsonHelpers.Truncate(json, 12000);
        }
        catch
        {
            return null;
        }
    }

    private static string Compact(string? text, int max)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }

        var single = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        while (single.Contains("  ", StringComparison.Ordinal))
        {
            single = single.Replace("  ", " ", StringComparison.Ordinal);
        }

        return single.Length <= max ? single : single[..max] + "…";
    }
}
