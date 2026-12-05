using System.Diagnostics;
using System.Text;

namespace CbRemote.Server;

/// <summary>网页看板使用的查询与控制接口。</summary>
public static class ApiEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/api/health", (ModeState mode) => Results.Json(new
        {
            ok = true,
            version = AppInfo.Version,
            mode = mode.Current,
            time = DateTimeOffset.UtcNow
        }));

        app.MapGet("/api/snapshot", (
            string? sessionId,
            EventStore store,
            ApprovalService approvals,
            ModeState mode,
            FeedbackQueue feedback,
            RemoteOptions options,
            SseHub hub) =>
        {
            var sessions = store.Sessions();
            var id = sessionId;

            if (string.IsNullOrWhiteSpace(id) || store.Session(id) is null)
            {
                id = sessions.FirstOrDefault()?.Id;
            }

            var session = id is null ? null : store.Session(id);
            var approvalsForUi = approvals.Pending().Concat(approvals.Recent(20)).ToArray();

            return Results.Json(new
            {
                server = new
                {
                    version = AppInfo.Version,
                    startedAt = AppInfo.StartedAt,
                    uptimeSeconds = (int)(DateTimeOffset.UtcNow - AppInfo.StartedAt).TotalSeconds,
                    mode = mode.Current,
                    approvalWaitSeconds = options.ApprovalWaitSeconds,
                    streamClients = hub.Count
                },
                sessions,
                sessionId = id,
                session,
                events = id is null ? Array.Empty<SessionEvent>() : store.Events(id, 400),
                approvals = approvalsForUi,
                feedback = feedback.Counts()
            });
        });

        app.MapGet("/api/stream", StreamAsync);

        app.MapPost("/api/approvals/{id}/decide", (
            string id,
            DecideRequest request,
            HttpContext context,
            ApprovalService approvals) =>
        {
            var reason = request.Reason?.Trim();
            if (reason is { Length: > 2000 })
            {
                reason = reason[..2000];
            }

            var by = context.Connection.RemoteIpAddress?.ToString() ?? "web";
            var ok = approvals.Decide(id, request.Approve, reason, by);

            return ok
                ? Results.Json(new { ok = true })
                : Results.Conflict(new { error = "该审批已结束或不存在" });
        });

        app.MapPost("/api/sessions/{id}/instruct", (
            string id,
            InstructRequest request,
            EventStore store,
            FeedbackQueue feedback) =>
        {
            var session = store.Session(id);
            if (session is null)
            {
                return Results.NotFound(new { error = "未知会话" });
            }

            var text = request.Text?.Trim();
            if (string.IsNullOrWhiteSpace(text))
            {
                return Results.BadRequest(new { error = "意见不能为空" });
            }

            if (text.Length > 4000)
            {
                text = text[..4000];
            }

            feedback.Enqueue(id, text);
            store.Add(new SessionEvent
            {
                SessionId = id,
                Type = "remote.instruction.queued",
                Category = "message",
                Title = "远程意见（已排队）",
                Summary = text.Length <= 200 ? text : text[..200] + "…",
                Content = text,
                Cwd = session.Cwd,
                Host = session.Host
            });

            return Results.Json(new { queued = feedback.Count(id) });
        });

        app.MapPost("/api/mode", (ModeRequest request, ModeState mode, SseHub hub) =>
        {
            if (!mode.Set(request.Mode))
            {
                return Results.BadRequest(new { error = "mode 必须是 off / risky / writes / all" });
            }

            hub.Broadcast("mode", new { mode = mode.Current });
            return Results.Json(new { mode = mode.Current });
        });

        app.MapPost("/api/admin/clear", (bool? confirm, EventStore store, ApprovalService approvals) =>
        {
            if (approvals.Pending().Count > 0 && confirm != true)
            {
                return Results.Conflict(new { error = "还有待审批请求，确认清空请带 ?confirm=true" });
            }

            store.Clear();
            return Results.Json(new { ok = true });
        });

        app.MapGet("/api/workspace/git-diff", GitDiffAsync);
    }

    private static async Task StreamAsync(HttpContext context, SseHub hub, CancellationToken cancellationToken)
    {
        context.Response.ContentType = "text/event-stream; charset=utf-8";
        context.Response.Headers.CacheControl = "no-cache, no-transform";
        context.Response.Headers.Connection = "keep-alive";
        context.Response.Headers["X-Accel-Buffering"] = "no";

        var (id, reader) = hub.Subscribe();

        try
        {
            await context.Response.WriteAsync(
                $"event: hello\ndata: {{\"version\":\"{AppInfo.Version}\"}}\n\n",
                cancellationToken);
            await context.Response.Body.FlushAsync(cancellationToken);

            while (!cancellationToken.IsCancellationRequested)
            {
                string? message = null;
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                wait.CancelAfter(TimeSpan.FromSeconds(15));

                try
                {
                    message = await reader.ReadAsync(wait.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // 心跳间隔到了。
                }

                if (message is null)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    await context.Response.WriteAsync(": ping\n\n", cancellationToken);
                }
                else
                {
                    await context.Response.WriteAsync(message, cancellationToken);
                }

                await context.Response.Body.FlushAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            // 浏览器断开。
        }
        catch (IOException)
        {
            // 浏览器断开。
        }
        finally
        {
            hub.Unsubscribe(id);
        }
    }

    private static async Task<IResult> GitDiffAsync(string? sessionId, EventStore store)
    {
        var session = store.Session(sessionId);
        if (session is null)
        {
            return Results.BadRequest(new { error = "未知会话" });
        }

        var cwd = session.Cwd;
        if (string.IsNullOrWhiteSpace(cwd) || !Directory.Exists(cwd))
        {
            return Results.BadRequest(new { error = "工作区目录不存在" });
        }

        var (unstaged, unstagedError) = await RunGitAsync(cwd, "diff", "--no-color", "--");
        var (staged, stagedError) = await RunGitAsync(cwd, "diff", "--cached", "--no-color", "--");

        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(staged))
        {
            sb.Append(staged);
        }

        if (!string.IsNullOrWhiteSpace(unstaged))
        {
            sb.Append(unstaged);
        }

        var diff = sb.ToString();
        if (diff.Length > 400_000)
        {
            diff = diff[..400_000] + "\n…（已截断）";
        }

        var error = string.IsNullOrWhiteSpace(unstagedError) ? stagedError : unstagedError;
        return Results.Json(new { cwd, diff, error });
    }

    private static async Task<(string Output, string? Error)> RunGitAsync(string cwd, params string[] args)
    {
        try
        {
            var info = new ProcessStartInfo("git")
            {
                WorkingDirectory = cwd,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            foreach (var arg in args)
            {
                info.ArgumentList.Add(arg);
            }

            using var process = Process.Start(info);
            if (process is null)
            {
                return ("", "无法启动 git");
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit(15000))
            {
                try
                {
                    process.Kill(true);
                }
                catch
                {
                    // 忽略。
                }

                return ("", "git 执行超时");
            }

            var stdout = await stdoutTask;
            var stderr = await stderrTask;

            return (stdout, process.ExitCode == 0 ? null : stderr.Trim());
        }
        catch (Exception ex)
        {
            return ("", ex.Message);
        }
    }
}
